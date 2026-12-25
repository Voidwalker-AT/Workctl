Set-StrictMode -Version Latest

$script:AuthServiceName        = 'QualDisposableTestSvc'
$script:AuthServiceAccount     = 'NT AUTHORITY\LocalService'
$script:AuthStartupType        = 'Manual'
$script:AuthServiceType        = 'Win32OwnProcess'
$script:AuthLaunchProtection   = 'None'
$script:AuthBrokerDir          = 'C:\Program Files\WorkCtl\ElevationBroker'
$script:AuthQualDir            = 'C:\Program Files\WorkCtl\Qualification'
$script:AuthNonceDir           = 'C:\ProgramData\WorkCtl\ElevationBroker'
$script:AuthNonceFile          = 'C:\ProgramData\WorkCtl\ElevationBroker\broker_nonces.json'
$script:AuthOwnershipDir       = 'C:\ProgramData\WorkCtl\QualificationRuns'
$script:FixtureManifestName    = 'qualification_fixture_manifest.json'
$script:RunContextSchemaVer    = '1.0'
$script:LedgerSchemaVer        = '1.0'

$script:SidLocalSystem         = 'S-1-5-18'
$script:SidBuiltinAdmins       = 'S-1-5-32-544'
$script:SidTrustedInstaller    = 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
$script:SidCreatorOwner        = 'S-1-3-0'

$script:ValidLedgerStates = @(
    'Planned','CreationAttempted','CreationVerified','CreationFailed',
    'CleanupPending','CleanupVerified','UnresolvedOwnership','PreExistingUntouched'
)
$script:RequiredResourceKeys = @('BrokerDir','QualDir','NonceDir','NonceFile','Service')

function Get-Sc4AuthoritativeConstants {
    [CmdletBinding()] param()
    return [ordered]@{
        ServiceName = $script:AuthServiceName; ServiceAccount = $script:AuthServiceAccount
        StartupType = $script:AuthStartupType; ServiceType = $script:AuthServiceType
        LaunchProtection = $script:AuthLaunchProtection; BrokerDir = $script:AuthBrokerDir
        QualDir = $script:AuthQualDir; NonceDir = $script:AuthNonceDir
        NonceFile = $script:AuthNonceFile; OwnershipDir = $script:AuthOwnershipDir
        FixtureManifestName = $script:FixtureManifestName
    }
}

$script:Sc4ExpectedServiceName      = $script:AuthServiceName
$script:Sc4ExpectedServiceAccount   = $script:AuthServiceAccount
$script:Sc4ExpectedServiceStartMode = $script:AuthStartupType
$script:AuthExpectedEvidenceZipSha  = '472d5946883f0f2391712a893c9d351859c0b69a0bf51fe2ea393d012558fd40'

function Get-Sc4ExpectedConstants {
    [CmdletBinding()] param()
    return [ordered]@{
        ServiceName      = $script:AuthServiceName
        ServiceAccount   = $script:AuthServiceAccount
        ServiceStartMode = $script:AuthStartupType
        ServiceType      = $script:AuthServiceType
        LaunchProtection = $script:AuthLaunchProtection
        BrokerDir        = $script:AuthBrokerDir
        QualDir          = $script:AuthQualDir
        NonceDir         = $script:AuthNonceDir
        NonceFile        = $script:AuthNonceFile
        LedgerDir        = $script:AuthOwnershipDir
        LedgerPath       = (Join-Path $script:AuthOwnershipDir 'sc4_ownership_ledger.json')
        LockPath         = (Join-Path $script:AuthOwnershipDir 'sc4_qualification.lock')
        FixtureManifestName = $script:FixtureManifestName
        ExpectedEvidenceZipSha256 = $script:AuthExpectedEvidenceZipSha
    }
}

function Get-Sc4SealedCandidateManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$CandidateDir,
        [Parameter(Mandatory)][string]$EvidenceZipPath,
        [string]$ExpectedEvidenceZipSha256 = $script:AuthExpectedEvidenceZipSha
    )
    return Read-Sc4SealedManifest -EvidenceZipPath $EvidenceZipPath -ExpectedEvidenceZipSha256 $ExpectedEvidenceZipSha256 -CandidateRoot $CandidateDir
}
function Stop-Sc4WithError {
    param([Parameter(Mandatory)][string]$Code, [Parameter(Mandatory)][string]$Message)
    $ex = New-Object System.InvalidOperationException("[$Code] $Message")
    $ex.Data['Sc4ErrorCode'] = $Code
    throw $ex
}

function Test-Sc4IsElevatedAdmin {
    [CmdletBinding()] param()
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    return (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-Sc4Sha256Hex {
    param([Parameter(Mandatory)][string]$LiteralPath)
    if (-not (Test-Path -LiteralPath $LiteralPath -PathType Leaf)) {
        Stop-Sc4WithError -Code 'FILE_NOT_FOUND' -Message "Cannot hash missing file: $LiteralPath"
    }
    return (Get-FileHash -Algorithm SHA256 -LiteralPath $LiteralPath).Hash.ToLowerInvariant()
}

function Get-Sc4BytesSha256Hex {
    param([Parameter(Mandatory)][byte[]]$Bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '').ToLowerInvariant()) }
    finally { $sha.Dispose() }
}

function Enter-Sc4OperationLock {
    [CmdletBinding()]
    param([Parameter(Mandatory)][Alias("LockPath")][string]$LockFilePath)
    $parent = Split-Path -Parent $LockFilePath
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        [void][IO.Directory]::CreateDirectory($parent)
    }
    try {
        return [IO.File]::Open($LockFilePath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    } catch {
        Stop-Sc4WithError -Code 'OPERATION_LOCK_HELD' -Message "Another qualification operation holds exclusive lock '$LockFilePath'."
    }
}

function Exit-Sc4OperationLock {
    [CmdletBinding()]
    param([object]$LockHandle, [string]$LockFilePath = '')
    if ($null -ne $LockHandle) {
        try { $LockHandle.Dispose() } catch {}
    }
    if (-not [string]::IsNullOrWhiteSpace($LockFilePath) -and (Test-Path -LiteralPath $LockFilePath -PathType Leaf)) {
        Remove-Item -LiteralPath $LockFilePath -Force -ErrorAction SilentlyContinue
    }
}

function Write-Sc4AtomicJson {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Alias("Path")][string]$LiteralPath,
        [Parameter(Mandatory)][Alias("Object")][object]$Data,
        [int]$Depth = 12,
        [switch]$CreateNewOnly,
        [switch]$SimulateInterruptedWrite
    )
    if ($CreateNewOnly -and (Test-Path -LiteralPath $LiteralPath)) {
        Stop-Sc4WithError -Code 'EXCLUSIVE_FILE_EXISTS' -Message "Refusing to overwrite pre-existing file: $LiteralPath"
    }
    $parent = Split-Path -Parent $LiteralPath
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        [void][IO.Directory]::CreateDirectory($parent)
    }
    $json = $Data | ConvertTo-Json -Depth $Depth
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $bytes = $utf8NoBom.GetBytes($json)
    $tmpPath = "$LiteralPath.tmp.$([Guid]::NewGuid().ToString('N').Substring(0,8))"

    $fs = [IO.File]::Open($tmpPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        if ($SimulateInterruptedWrite) {
            $half = [Math]::Max(1, [int]($bytes.Length / 2))
            $fs.Write($bytes, 0, $half)
            $fs.Flush($true)
            Stop-Sc4WithError -Code 'SIMULATED_LEDGER_WRITE_INTERRUPTION' -Message "Simulated interrupted atomic write to $LiteralPath."
        }
        $fs.Write($bytes, 0, $bytes.Length)
        $fs.Flush($true)
    } catch {
        $fs.Dispose()
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue }
        throw
    }
    $fs.Dispose()

    if ($CreateNewOnly) {
        if (Test-Path -LiteralPath $LiteralPath) {
            Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue
            Stop-Sc4WithError -Code 'EXCLUSIVE_FILE_EXISTS' -Message "Target appeared concurrently before exclusive move: $LiteralPath"
        }
        [IO.File]::Move($tmpPath, $LiteralPath)
    } elseif (Test-Path -LiteralPath $LiteralPath -PathType Leaf) {
        [IO.File]::Replace($tmpPath, $LiteralPath, [NullString]::Value, $true)
    } else {
        [IO.File]::Move($tmpPath, $LiteralPath)
    }
}

# ER-01: Explicit manifest-relative path selection (no PowerShell -or string fallback)
function Resolve-Sc4ManifestRelativePath {
    [CmdletBinding()] param([Parameter(Mandatory)][object]$Entry)
    $hasRel = ($null -ne $Entry.PSObject.Properties['relative_path']) -and (-not [string]::IsNullOrWhiteSpace([string]$Entry.relative_path))
    $hasPath = ($null -ne $Entry.PSObject.Properties['path']) -and (-not [string]::IsNullOrWhiteSpace([string]$Entry.path))
    if (-not $hasRel -and -not $hasPath) { Stop-Sc4WithError -Code 'MANIFEST_PATH_MISSING' -Message 'Manifest entry has neither relative_path nor path.' }
    if ($hasRel -and $hasPath) {
        $r1 = ([string]$Entry.relative_path).Trim().Replace('\', '/')
        $r2 = ([string]$Entry.path).Trim().Replace('\', '/')
        if (-not $r1.Equals($r2, [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Sc4WithError -Code 'MANIFEST_PATH_AMBIGUOUS' -Message "Conflicting relative_path ('$r1') and path ('$r2')."
        }
    }
    $raw = if ($hasRel) { ([string]$Entry.relative_path).Trim() } else { ([string]$Entry.path).Trim() }
    if ([string]::IsNullOrWhiteSpace($raw)) { Stop-Sc4WithError -Code 'MANIFEST_PATH_EMPTY' -Message 'Manifest relative path is empty.' }
    if ([IO.Path]::IsPathRooted($raw) -or $raw.StartsWith('/') -or $raw.StartsWith('\') -or $raw.Contains(':')) {
        Stop-Sc4WithError -Code 'MANIFEST_PATH_ROOTED' -Message "Manifest path must be relative: '$raw'"
    }
    $norm = $raw.Replace('\', '/')
    foreach ($seg in $norm.Split('/')) {
        if ([string]::IsNullOrEmpty($seg) -or $seg -eq '.' -or $seg -eq '..') {
            Stop-Sc4WithError -Code 'MANIFEST_PATH_TRAVERSAL' -Message "Manifest path contains invalid/traversal segment: '$raw'"
        }
    }
    return $norm
}

function Assert-Sc4PathContained {
    param([Parameter(Mandatory)][string]$RootDir, [Parameter(Mandatory)][string]$CandidatePath)
    $rootFull = [IO.Path]::GetFullPath($RootDir).TrimEnd('\') + '\'
    $candFull = [IO.Path]::GetFullPath($CandidatePath)
    if (-not $candFull.StartsWith($rootFull, [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Sc4WithError -Code 'PATH_CONTAINMENT_VIOLATION' -Message "Path '$candFull' escapes root '$rootFull'."
    }
    return $candFull
}

function Read-Sc4SealedManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$EvidenceZipPath,
        [Parameter(Mandatory)][string]$ExpectedEvidenceZipSha256,
        [Parameter(Mandatory)][string]$CandidateRoot
    )
    if ([string]::IsNullOrWhiteSpace($ExpectedEvidenceZipSha256) -or $ExpectedEvidenceZipSha256 -match '<|>' -or $ExpectedEvidenceZipSha256 -notmatch '^[0-9a-fA-F]{64}$') {
        Stop-Sc4WithError -Code 'INVALID_EXPECTED_ZIP_HASH' -Message 'ExpectedEvidenceZipSha256 must be an explicit 64-hex SHA-256 string.'
    }
    if (-not (Test-Path -LiteralPath $EvidenceZipPath -PathType Leaf)) { Stop-Sc4WithError -Code 'EVIDENCE_ZIP_MISSING' -Message "Evidence ZIP not found: $EvidenceZipPath" }
    $actualZipSha = Get-Sc4Sha256Hex -LiteralPath $EvidenceZipPath
    if ($actualZipSha -ne $ExpectedEvidenceZipSha256.ToLowerInvariant()) {
        Stop-Sc4WithError -Code 'EVIDENCE_ZIP_HASH_MISMATCH' -Message "Evidence ZIP SHA-256 mismatch: actual=$actualZipSha"
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($EvidenceZipPath)
    $manifestBytes = $null
    try {
        $entry = $zip.GetEntry('retained_candidate_manifest.json')
        if ($null -eq $entry) { Stop-Sc4WithError -Code 'SEALED_MANIFEST_MISSING' -Message 'retained_candidate_manifest.json missing from sealed Evidence ZIP.' }
        $ms = New-Object IO.MemoryStream
        try { $s = $entry.Open(); try { $s.CopyTo($ms) } finally { $s.Dispose() }; $manifestBytes = $ms.ToArray() } finally { $ms.Dispose() }
    } finally { $zip.Dispose() }

    $sealedManifestSha = Get-Sc4BytesSha256Hex -Bytes $manifestBytes
    $localManifestPath = Join-Path $CandidateRoot 'retained_candidate_manifest.json'
    if (-not (Test-Path -LiteralPath $localManifestPath -PathType Leaf)) { Stop-Sc4WithError -Code 'LOCAL_MANIFEST_MISSING' -Message "Missing $localManifestPath" }
    if ((Get-Sc4Sha256Hex -LiteralPath $localManifestPath) -ne $sealedManifestSha) {
        Stop-Sc4WithError -Code 'LOCAL_MANIFEST_DIVERGENCE' -Message 'Local candidate manifest diverges from sealed archive.'
    }

    $manifestObj = ([Text.Encoding]::UTF8.GetString($manifestBytes)) | ConvertFrom-Json
    if ($null -eq $manifestObj.files -or $manifestObj.files.Count -eq 0) { Stop-Sc4WithError -Code 'MANIFEST_EMPTY' -Message 'Sealed manifest has zero entries.' }

    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $entries = New-Object 'System.Collections.Generic.List[object]'
    foreach ($f in $manifestObj.files) {
        $rel = Resolve-Sc4ManifestRelativePath -Entry $f
        if (-not $seen.Add($rel)) { Stop-Sc4WithError -Code 'MANIFEST_DUPLICATE_PATH' -Message "Duplicate manifest path: '$rel'" }
        $sha = ([string]$f.sha256).Trim().ToLowerInvariant()
        if ($sha -notmatch '^[0-9a-f]{64}$') { Stop-Sc4WithError -Code 'MANIFEST_INVALID_HASH' -Message "Invalid SHA-256 for '$rel'" }
        $sz = [int64]$f.bytes
        if ($sz -lt 0) { Stop-Sc4WithError -Code 'MANIFEST_INVALID_SIZE' -Message "Negative byte size for '$rel'" }
        $entries.Add([PSCustomObject]@{ RelativePath = $rel; Bytes = $sz; Sha256 = $sha; Group = ($rel.Split('/')[0]); FileName = ($rel.Split('/')[-1]) }) | Out-Null
    }
    return [PSCustomObject]@{
        EvidenceZipPath = [IO.Path]::GetFullPath($EvidenceZipPath); EvidenceZipSha256 = $actualZipSha
        SealedManifestSha = $sealedManifestSha; CandidateRoot = [IO.Path]::GetFullPath($CandidateRoot); Entries = $entries.ToArray()
    }
}

function Test-Sc4CandidateInventory {
    [CmdletBinding()] param([Parameter(Mandatory)][object]$SealedManifest)
    $root = $SealedManifest.CandidateRoot
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { Stop-Sc4WithError -Code 'CANDIDATE_ROOT_MISSING' -Message "Candidate root missing: $root" }
    if (((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Stop-Sc4WithError -Code 'CANDIDATE_REPARSE_POINT' -Message "Candidate root is a reparse point." }

    $expectedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $brokerCount = 0; $qualCount = 0; $totalBytes = [int64]0
    foreach ($e in $SealedManifest.Entries) {
        [void]$expectedSet.Add($e.RelativePath)
        $fullPath = Assert-Sc4PathContained -RootDir $root -CandidatePath (Join-Path $root ($e.RelativePath.Replace('/', '\')))
        $cur = $fullPath
        while ($cur.Length -ge $root.Length) {
            if ((Test-Path -LiteralPath $cur) -and (((Get-Item -LiteralPath $cur -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
                Stop-Sc4WithError -Code 'CANDIDATE_REPARSE_POINT' -Message "Reparse point in candidate path: $cur"
            }
            $parent = Split-Path -Parent $cur; if ([string]::IsNullOrEmpty($parent) -or $parent -eq $cur) { break }; $cur = $parent
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) { Stop-Sc4WithError -Code 'CANDIDATE_FILE_MISSING' -Message "Missing candidate file: $($e.RelativePath)" }
        $fi = Get-Item -LiteralPath $fullPath -Force
        if ($fi.Length -ne $e.Bytes) { Stop-Sc4WithError -Code 'CANDIDATE_SIZE_MISMATCH' -Message "Size mismatch: $($e.RelativePath)" }
        if ((Get-Sc4Sha256Hex -LiteralPath $fullPath) -ne $e.Sha256) { Stop-Sc4WithError -Code 'CANDIDATE_HASH_MISMATCH' -Message "SHA-256 mismatch: $($e.RelativePath)" }
        $totalBytes += $fi.Length
        if ($e.Group -eq 'elevation_broker') { $brokerCount++ }
        if ($e.Group -eq 'qual_disposable_svc') { $qualCount++ }
    }
    if ($brokerCount -eq 0) { Stop-Sc4WithError -Code 'BROKER_INVENTORY_EMPTY' -Message 'Zero elevation_broker files.' }
    if ($qualCount -lt 4) { Stop-Sc4WithError -Code 'QUAL_INVENTORY_INCOMPLETE' -Message "Expected 4 qual_disposable_svc files, found $qualCount." }
    foreach ($af in (Get-ChildItem -LiteralPath $root -Recurse -File -Force)) {
        $rel = $af.FullName.Substring($root.TrimEnd('\').Length + 1).Replace('\', '/')
        if ($rel -eq 'retained_candidate_manifest.json') { continue }
        if (-not $expectedSet.Contains($rel)) { Stop-Sc4WithError -Code 'CANDIDATE_UNEXPECTED_FILE' -Message "Unexpected candidate file: $rel" }
    }
    return [PSCustomObject]@{ VerifiedFileCount = $SealedManifest.Entries.Count; BrokerFileCount = $brokerCount; QualFileCount = $qualCount; TotalBytes = $totalBytes }
}

# ==============================================================================
# ER-02 / OT-01 / OT-02: SID-BASED TRUST, ANCESTOR CHAIN & ACL HARDENING
# ==============================================================================

function Test-Sc4SafeAccountSid {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$SidValue,
        [switch]$AllowCurrentUserOwnerForRehearsal,
        [switch]$AllowLocalServiceRead
    )
    $trustedOwners = @(
        'S-1-5-18',     # SYSTEM
        'S-1-5-32-544', # BUILTIN\Administrators
        'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464' # NT SERVICE\TrustedInstaller
    )
    if ($trustedOwners -contains $SidValue) { return $true }
    if ($AllowCurrentUserOwnerForRehearsal) {
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        if ($SidValue -eq $me) { return $true }
    }
    if ($AllowLocalServiceRead -and $SidValue -eq 'S-1-5-19') { return $true }
    return $false
}

function Test-Sc4ProtectedPathTrust {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$AllowCurrentUserOwnerForRehearsal,
        [switch]$AllowLocalServiceWrite,
        [string]$ContextLabel = 'path',
        [switch]$NoThrow
    )
    $reasons = New-Object 'System.Collections.Generic.List[string]'
    if (-not (Test-Path -LiteralPath $Path)) {
        $reasons.Add("Path does not exist: $Path")
    } else {
        $item = Get-Item -LiteralPath $Path -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            $reasons.Add("Reparse point rejected for $ContextLabel`: $Path")
        }
        try {
            $acl = Get-Acl -LiteralPath $Path
            $ownerSid = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
            if (-not (Test-Sc4SafeAccountSid -SidValue $ownerSid -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal)) {
                $reasons.Add("Untrusted owner SID '$ownerSid' on $ContextLabel`: $Path")
            }
            $writeMask = [Security.AccessControl.FileSystemRights]::Write -bor
                         [Security.AccessControl.FileSystemRights]::WriteData -bor
                         [Security.AccessControl.FileSystemRights]::CreateFiles -bor
                         [Security.AccessControl.FileSystemRights]::AppendData -bor
                         [Security.AccessControl.FileSystemRights]::CreateDirectories -bor
                         [Security.AccessControl.FileSystemRights]::WriteExtendedAttributes -bor
                         [Security.AccessControl.FileSystemRights]::WriteAttributes -bor
                         [Security.AccessControl.FileSystemRights]::Delete -bor
                         [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor
                         [Security.AccessControl.FileSystemRights]::Modify -bor
                         [Security.AccessControl.FileSystemRights]::FullControl -bor
                         [Security.AccessControl.FileSystemRights]::ChangePermissions -bor
                         [Security.AccessControl.FileSystemRights]::TakeOwnership

            foreach ($rule in $acl.Access) {
                if ($rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) { continue }
                if (($rule.FileSystemRights -band $writeMask) -eq 0) { continue }
                $sid = $null
                try {
                    if ($rule.IdentityReference -is [Security.Principal.SecurityIdentifier]) {
                        $sid = $rule.IdentityReference.Value
                    } else {
                        $sid = $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
                    }
                } catch {
                    $reasons.Add("Unresolvable writable ACE identity '$($rule.IdentityReference)' on $ContextLabel`: $Path")
                    continue
                }
                if ($AllowLocalServiceWrite -and $sid -eq 'S-1-5-19') { continue }
                if (-not (Test-Sc4SafeAccountSid -SidValue $sid -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal)) {
                    $reasons.Add("Disallowed writable ACE for SID '$sid' ($($rule.FileSystemRights)) on $ContextLabel`: $Path")
                }
            }
        } catch {
            $reasons.Add("ACL inspection failed on $ContextLabel ($Path): $($_.Exception.Message)")
        }
    }

    $trusted = ($reasons.Count -eq 0)
    $result = [PSCustomObject]@{
        Path      = $Path
        Context   = $ContextLabel
        IsTrusted = $trusted
        Reasons   = $reasons.ToArray()
    }
    if (-not $trusted -and -not $NoThrow) {
        Stop-Sc4WithError -Code 'PROTECTED_PATH_UNTRUSTED' -Message ($reasons -join '; ')
    }
    return $result
}

function Test-Sc4AncestorChainTrust {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TargetPath,
        [string]$StopAtRoot = $null,
        [switch]$AllowCurrentUserOwnerForRehearsal,
        [switch]$CheckAclOnExistingAncestors,
        [switch]$NoThrow
    )
    $reasons = New-Object 'System.Collections.Generic.List[string]'
    $full = [IO.Path]::GetFullPath($TargetPath)
    $stopNorm = if ([string]::IsNullOrWhiteSpace($StopAtRoot)) { $null } else { [IO.Path]::GetFullPath($StopAtRoot).TrimEnd('\') }
    $cur = Split-Path -Parent $full
    while (-not [string]::IsNullOrWhiteSpace($cur)) {
        $curNorm = $cur.TrimEnd('\')
        $isDriveRoot = ($curNorm -match '^[A-Za-z]:$')
        if (Test-Path -LiteralPath $cur) {
            $item = Get-Item -LiteralPath $cur -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                $reasons.Add("Ancestor reparse point rejected: $cur")
            }
            if ($CheckAclOnExistingAncestors -and -not $isDriveRoot) {
                $osProgramData = [Environment]::GetFolderPath('CommonApplicationData').TrimEnd('\')
                if ($curNorm.Equals($osProgramData, [StringComparison]::OrdinalIgnoreCase)) {
                    # OS C:\ProgramData permits standard Users container creation by default; verify owner is OS-trusted
                    # (and reparse check already ran above). Every descendant (C:\ProgramData\WorkCtl and below) gets full ACL enforcement.
                    try {
                        $pdOwner = (Get-Acl -LiteralPath $cur).GetOwner([Security.Principal.SecurityIdentifier]).Value
                        if (-not (Test-Sc4SafeAccountSid -SidValue $pdOwner)) {
                            $reasons.Add("Untrusted owner SID '$pdOwner' on OS ProgramData root: $cur")
                        }
                    } catch {
                        $reasons.Add("ACL inspection failed on OS ProgramData root ($cur): $($_.Exception.Message)")
                    }
                } else {
                    $r = Test-Sc4ProtectedPathTrust -Path $cur -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel 'ancestor' -NoThrow
                    if (-not $r.IsTrusted) {
                        foreach ($x in $r.Reasons) { $reasons.Add($x) }
                    }
                }
            }
        }
        if ($stopNorm -and $curNorm.Equals($stopNorm, [StringComparison]::OrdinalIgnoreCase)) { break }
        if ($isDriveRoot) { break }
        $parent = Split-Path -Parent $cur
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $cur) { break }
        $cur = $parent
    }
    $ok = ($reasons.Count -eq 0)
    if (-not $ok -and -not $NoThrow) {
        Stop-Sc4WithError -Code 'ANCESTOR_TRUST_FAILED' -Message ($reasons -join '; ')
    }
    return [PSCustomObject]@{ TargetPath = $full; IsTrusted = $ok; Reasons = $reasons.ToArray() }
}

function Set-Sc4HardenedDirectoryAcl {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$GrantLocalServiceReadExecute,
        [switch]$GrantLocalServiceModify,
        [switch]$GrantUsersReadExecute,
        [switch]$RehearsalMode
    )
    if ($RehearsalMode) {
        # In non-privileged rehearsal mode, strip inherited Temp/AppContainer ACEs by applying a clean
        # non-inherited ACL granting FullControl solely to SYSTEM, Administrators, and current user.
        $rAcl = New-Object System.Security.AccessControl.DirectorySecurity
        $rAcl.SetAccessRuleProtection($true, $false)
        $rInh = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
        $rProp = [Security.AccessControl.PropagationFlags]::None
        $rAllow = [Security.AccessControl.AccessControlType]::Allow
        $meSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $rAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')), [Security.AccessControl.FileSystemRights]::FullControl, $rInh, $rProp, $rAllow)))
        $rAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')), [Security.AccessControl.FileSystemRights]::FullControl, $rInh, $rProp, $rAllow)))
        $rAcl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($meSid, [Security.AccessControl.FileSystemRights]::FullControl, $rInh, $rProp, $rAllow)))
        Set-Acl -LiteralPath $Path -AclObject $rAcl
        return Test-Sc4ProtectedPathTrust -Path $Path -AllowCurrentUserOwnerForRehearsal -ContextLabel 'rehearsal_dir'
    }
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inheritFlags = [Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit
    $propFlags = [Security.AccessControl.PropagationFlags]::None
    $allow = [Security.AccessControl.AccessControlType]::Allow

    $sysSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')
    $admSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $lsSid  = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-19')
    $usrSid = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-545')

    $acl.SetOwner($admSid)
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sysSid, [Security.AccessControl.FileSystemRights]::FullControl, $inheritFlags, $propFlags, $allow)))
    $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($admSid, [Security.AccessControl.FileSystemRights]::FullControl, $inheritFlags, $propFlags, $allow)))
    if ($GrantLocalServiceModify) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($lsSid, [Security.AccessControl.FileSystemRights]::Modify, $inheritFlags, $propFlags, $allow)))
    } elseif ($GrantLocalServiceReadExecute) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($lsSid, [Security.AccessControl.FileSystemRights]::ReadAndExecute, $inheritFlags, $propFlags, $allow)))
    }
    if ($GrantUsersReadExecute) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($usrSid, [Security.AccessControl.FileSystemRights]::ReadAndExecute, $inheritFlags, $propFlags, $allow)))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
    return Test-Sc4ProtectedPathTrust -Path $Path -AllowLocalServiceWrite:$GrantLocalServiceModify -ContextLabel 'hardened_dir'
}

function New-Sc4ProtectedDirectoryExclusive {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Path,
        [switch]$AllowExistingIfParent,
        [switch]$GrantLocalServiceReadExecute,
        [switch]$GrantLocalServiceModify,
        [switch]$GrantUsersReadExecute,
        [switch]$RehearsalMode
    )
    $full = [IO.Path]::GetFullPath($Path)
    if (Test-Path -LiteralPath $full) {
        if (-not $AllowExistingIfParent) {
            Stop-Sc4WithError -Code 'TARGET_COLLISION' -Message "Protected target directory already exists (exclusive creation required): $full"
        }
    } else {
        $parent = Split-Path -Parent $full
        if ($parent -and -not (Test-Path -LiteralPath $parent)) {
            [void](New-Sc4ProtectedDirectoryExclusive -Path $parent -AllowExistingIfParent -RehearsalMode:$RehearsalMode)
        }
        [void][IO.Directory]::CreateDirectory($full)
    }
    $trust = Set-Sc4HardenedDirectoryAcl -Path $full `
        -GrantLocalServiceReadExecute:$GrantLocalServiceReadExecute `
        -GrantLocalServiceModify:$GrantLocalServiceModify `
        -GrantUsersReadExecute:$GrantUsersReadExecute `
        -RehearsalMode:$RehearsalMode
    return $trust
}

# ==============================================================================
# ER-03 / OT-02: ATOMIC DEPLOYMENT COPY, PER-FILE TRUST & FIXTURE MANIFEST
# ==============================================================================

function Copy-Sc4AndVerifyGroup {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$SealedManifest,
        [Parameter(Mandatory)][ValidateSet('elevation_broker','qual_disposable_svc')][string]$Group,
        [Parameter(Mandatory)][string]$DestinationDir,
        [switch]$AllowCurrentUserOwnerForRehearsal
    )
    $null = Test-Sc4ProtectedPathTrust -Path $DestinationDir -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel "dest_$Group"
    $entries = @($SealedManifest.Entries | Where-Object { $_.Group -eq $Group })
    if ($entries.Count -eq 0) {
        Stop-Sc4WithError -Code 'GROUP_EMPTY' -Message "No entries in sealed manifest for group '$Group'."
    }
    $createdFiles = New-Object 'System.Collections.Generic.List[object]'
    foreach ($e in $entries) {
        $src = Assert-Sc4PathContained -RootDir $SealedManifest.CandidateRoot -CandidatePath (Join-Path $SealedManifest.CandidateRoot ($e.RelativePath.Replace('/', '\')))
        $leaf = [IO.Path]::GetFileName($src)
        if ([string]::IsNullOrWhiteSpace($leaf) -or $leaf -ne $e.FileName) {
            Stop-Sc4WithError -Code 'DEPLOY_FILENAME_MISMATCH' -Message "Leaf filename mismatch for $($e.RelativePath)."
        }
        $dst = Assert-Sc4PathContained -RootDir $DestinationDir -CandidatePath (Join-Path $DestinationDir $leaf)
        if (Test-Path -LiteralPath $dst) {
            Stop-Sc4WithError -Code 'DEPLOY_FILE_COLLISION' -Message "Destination file already exists: $dst"
        }
        [IO.File]::Copy($src, $dst, $false)
        $fi = Get-Item -LiteralPath $dst -Force
        if (($fi.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Stop-Sc4WithError -Code 'DEPLOY_REPARSE_DETECTED' -Message "Deployed file is a reparse point: $dst"
        }
        if ($fi.Length -ne $e.Bytes) {
            Stop-Sc4WithError -Code 'DEPLOY_SIZE_MISMATCH' -Message "Deployed size mismatch for $leaf"
        }
        $actualSha = Get-Sc4Sha256Hex -LiteralPath $dst
        if ($actualSha -ne $e.Sha256) {
            Stop-Sc4WithError -Code 'DEPLOY_HASH_MISMATCH' -Message "Deployed SHA-256 mismatch for $leaf"
        }
        $null = Test-Sc4ProtectedPathTrust -Path $dst -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel "deployed_$leaf"
        $createdFiles.Add([PSCustomObject]@{
            FileName       = $leaf
            ExpectedSha256 = $actualSha
            ExpectedBytes  = [int64]$fi.Length
        })
    }
    return ,$createdFiles.ToArray()
}

function Write-Sc4QualificationFixtureManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$SealedManifest,
        [Parameter(Mandatory)][string]$BrokerDir,
        [Parameter(Mandatory)][string]$QualDir,
        [switch]$AllowCurrentUserOwnerForRehearsal
    )
    $qualEntries = @($SealedManifest.Entries | Where-Object { $_.Group -eq 'qual_disposable_svc' } | Sort-Object FileName)
    if ($qualEntries.Count -lt 4) {
        Stop-Sc4WithError -Code 'QUAL_FIXTURE_INCOMPLETE' -Message "Expected at least 4 qual_disposable_svc entries."
    }
    $exeEntry = $qualEntries | Where-Object { $_.FileName -ieq 'QualDisposableTestSvc.exe' } | Select-Object -First 1
    if (-not $exeEntry) {
        Stop-Sc4WithError -Code 'QUAL_EXE_MISSING' -Message 'QualDisposableTestSvc.exe missing from sealed manifest.'
    }
    # Strict schema match for C# QualificationFixtureManifest ([JsonUnmappedMemberHandling(Disallow)])
    # loaded by WorkCtl.ElevationBroker.exe from Path.Combine(brokerDir, 'qualification_fixture_manifest.json').
    $reqFilesSha = [ordered]@{}
    foreach ($qe in $qualEntries) {
        $reqFilesSha[$qe.FileName] = $qe.Sha256
    }
    $manifestObj = [ordered]@{
        SchemaVersion            = '1.0'
        ServiceName              = $script:Sc4ExpectedServiceName
        CanonicalExecutablePath  = (Join-Path ([IO.Path]::GetFullPath($QualDir)) 'QualDisposableTestSvc.exe')
        ExpectedExecutableSha256 = $exeEntry.Sha256
        RequiredServiceAccount   = $script:Sc4ExpectedServiceAccount
        RequiredStartupType      = $script:Sc4ExpectedServiceStartMode
        RequiredServiceType      = $script:AuthServiceType
        RequiredLaunchProtection = 'NONE'
        RequiredFilesSha256      = $reqFilesSha
    }
    $manifestPath = Assert-Sc4PathContained -RootDir $BrokerDir -CandidatePath (Join-Path $BrokerDir 'qualification_fixture_manifest.json')
    Write-Sc4AtomicJson -Path $manifestPath -Object $manifestObj -CreateNewOnly
    $null = Test-Sc4ProtectedPathTrust -Path $manifestPath -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel 'qualification_fixture_manifest'
    $fi = Get-Item -LiteralPath $manifestPath -Force
    return [PSCustomObject]@{
        Path           = $manifestPath
        FileName       = 'qualification_fixture_manifest.json'
        ExpectedSha256 = (Get-Sc4Sha256Hex -LiteralPath $manifestPath)
        ExpectedBytes  = [int64]$fi.Length
    }
}

# ==============================================================================
# OT-01: AUTHORITATIVE OWNERSHIP LEDGER VERIFICATION
# ==============================================================================

function Test-Sc4AuthoritativeLedger {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LedgerPath,
        [Parameter(Mandatory)][object]$ExpectedPaths,
        [switch]$AllowCurrentUserOwnerForRehearsal
    )
    $expectedLedgerFull = [IO.Path]::GetFullPath($ExpectedPaths.LedgerPath)
    $actualLedgerFull   = [IO.Path]::GetFullPath($LedgerPath)
    if (-not $actualLedgerFull.Equals($expectedLedgerFull, [StringComparison]::OrdinalIgnoreCase)) {
        Stop-Sc4WithError -Code 'LEDGER_PATH_MISMATCH' -Message "Ledger path '$actualLedgerFull' does not match authoritative path '$expectedLedgerFull'."
    }
    if (-not (Test-Path -LiteralPath $actualLedgerFull -PathType Leaf)) {
        Stop-Sc4WithError -Code 'LEDGER_MISSING' -Message "Authoritative ownership ledger not found: $actualLedgerFull"
    }
    $null = Test-Sc4AncestorChainTrust -TargetPath $actualLedgerFull -StopAtRoot $ExpectedPaths.TrustAnchorRoot -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -CheckAclOnExistingAncestors
    $null = Test-Sc4ProtectedPathTrust -Path (Split-Path -Parent $actualLedgerFull) -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel 'ledger_dir'
    $null = Test-Sc4ProtectedPathTrust -Path $actualLedgerFull -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -ContextLabel 'ownership_ledger'

    $ledger = $null
    try {
        $ledger = Get-Content -LiteralPath $actualLedgerFull -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Stop-Sc4WithError -Code 'LEDGER_CORRUPT_JSON' -Message "Ownership ledger JSON parse failed: $($_.Exception.Message)"
    }
    if ($null -eq $ledger -or $ledger.SchemaVersion -ne '1.0') {
        Stop-Sc4WithError -Code 'LEDGER_SCHEMA_INVALID' -Message "Ownership ledger SchemaVersion must be '1.0'."
    }
    if ([string]::IsNullOrWhiteSpace($ledger.RunId)) {
        Stop-Sc4WithError -Code 'LEDGER_RUNID_MISSING' -Message 'Ownership ledger missing RunId.'
    }
    if ($null -eq $ledger.Resources) {
        Stop-Sc4WithError -Code 'LEDGER_RESOURCES_MISSING' -Message 'Ownership ledger missing Resources object.'
    }

    $actualKeys = @($ledger.Resources.PSObject.Properties.Name | Sort-Object)
    $expectedKeys = @('BrokerDir', 'NonceDir', 'NonceFile', 'QualDir', 'Service')
    if ($actualKeys.Count -ne $expectedKeys.Count) {
        Stop-Sc4WithError -Code 'LEDGER_RESOURCE_KEYS_INVALID' -Message ("Ownership ledger must contain exact 5 resource keys ({0}); found ({1})." -f ($expectedKeys -join ','), ($actualKeys -join ','))
    }
    for ($i = 0; $i -lt $expectedKeys.Count; $i++) {
        if ($actualKeys[$i] -cne $expectedKeys[$i]) {
            Stop-Sc4WithError -Code 'LEDGER_RESOURCE_KEYS_INVALID' -Message ("Unexpected or missing ledger resource key at index $i`: expected '$($expectedKeys[$i])', found '$($actualKeys[$i])'.")
        }
    }

    # Exact path alignment against hardcoded authoritative constants
    $pairs = @(
        @{ Key = 'BrokerDir'; Actual = $ledger.Resources.BrokerDir.Path; Expected = $ExpectedPaths.BrokerDir },
        @{ Key = 'QualDir';   Actual = $ledger.Resources.QualDir.Path;   Expected = $ExpectedPaths.QualDir },
        @{ Key = 'NonceDir';  Actual = $ledger.Resources.NonceDir.Path;  Expected = $ExpectedPaths.NonceDir },
        @{ Key = 'NonceFile'; Actual = $ledger.Resources.NonceFile.Path; Expected = $ExpectedPaths.NonceFile }
    )
    foreach ($pair in $pairs) {
        if ([string]::IsNullOrWhiteSpace($pair.Actual)) {
            Stop-Sc4WithError -Code 'LEDGER_PATH_EMPTY' -Message "Ledger resource '$($pair.Key)' has empty Path."
        }
        $aFull = [IO.Path]::GetFullPath($pair.Actual).TrimEnd('\')
        $eFull = [IO.Path]::GetFullPath($pair.Expected).TrimEnd('\')
        if (-not $aFull.Equals($eFull, [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Sc4WithError -Code 'LEDGER_PATH_DRIFT' -Message "Ledger resource '$($pair.Key)' path '$aFull' does not match authoritative '$eFull'."
        }
    }

    $svcRes = $ledger.Resources.Service
    if ($svcRes.Name -cne $script:Sc4ExpectedServiceName) {
        Stop-Sc4WithError -Code 'LEDGER_SERVICE_NAME_INVALID' -Message "Ledger service name '$($svcRes.Name)' does not match '$($script:Sc4ExpectedServiceName)'."
    }
    $expectedExe = Join-Path $ExpectedPaths.QualDir 'QualDisposableTestSvc.exe'
    $expectedQuotedBin = '"{0}"' -f $expectedExe
    if ($svcRes.BinaryPath -ne $expectedQuotedBin) {
        Stop-Sc4WithError -Code 'LEDGER_SERVICE_BINPATH_INVALID' -Message "Ledger service BinaryPath '$($svcRes.BinaryPath)' does not match expected '$expectedQuotedBin'."
    }

    # Validate CreatedFiles entries (strict leaf filenames, valid SHA-256 hex, non-negative bytes)
    foreach ($dirKey in @('BrokerDir', 'QualDir')) {
        $cf = @($ledger.Resources.$dirKey.CreatedFiles)
        foreach ($entry in $cf) {
            if ([string]::IsNullOrWhiteSpace($entry.FileName) -or $entry.FileName.Contains('\') -or $entry.FileName.Contains('/') -or $entry.FileName.Contains('..')) {
                Stop-Sc4WithError -Code 'LEDGER_CREATEDFILE_INVALID' -Message "Invalid CreatedFiles FileName '$($entry.FileName)' in $dirKey."
            }
            if ($entry.ExpectedSha256 -notmatch '^[0-9a-f]{64}$') {
                Stop-Sc4WithError -Code 'LEDGER_CREATEDFILE_HASH_INVALID' -Message "Invalid ExpectedSha256 for '$($entry.FileName)' in $dirKey."
            }
            if ([int64]$entry.ExpectedBytes -lt 0) {
                Stop-Sc4WithError -Code 'LEDGER_CREATEDFILE_SIZE_INVALID' -Message "Invalid ExpectedBytes for '$($entry.FileName)' in $dirKey."
            }
        }
    }

    return $ledger
}

# ==============================================================================
# OT-05: AUTHORITATIVE TRI-STATE SCM OBSERVATION & CONFIG VERIFICATION
# ==============================================================================

function Get-Sc4ServiceState {
    [CmdletBinding()]
    param(
        [string]$ServiceName = $script:Sc4ExpectedServiceName,
        [scriptblock]$ServiceAdapter = $null
    )
    if ($null -ne $ServiceAdapter) {
        return (& $ServiceAdapter 'query' $ServiceName $null)
    }

    $scPath = Join-Path ([Environment]::GetFolderPath('System')) 'sc.exe'
    $qOut = & $scPath query $ServiceName 2>&1
    $qRc = $LASTEXITCODE
    $qText = ($qOut -join "`n")

    if ($qRc -eq 1060) {
        return [PSCustomObject]@{
            ServiceName      = $ServiceName
            ObservationState = 'ABSENT'
            NativeErrorCode  = 1060
            State            = 'ABSENT'
            Config           = $null
            RawOutput        = $qText
            Source           = 'sc.exe'
        }
    }
    if ($qRc -ne 0) {
        # Never equate access denied (5), delete pending (1072), or unknown errors with ABSENT
        $st = if ($qRc -eq 1072) { 'DELETE_PENDING' } else { 'UNKNOWN' }
        return [PSCustomObject]@{
            ServiceName      = $ServiceName
            ObservationState = 'UNKNOWN'
            NativeErrorCode  = $qRc
            State            = $st
            Config           = $null
            RawOutput        = $qText
            Source           = 'sc.exe'
        }
    }

    $stateName = 'UNKNOWN'
    if ($qText -match 'STATE\s*:\s*\d+\s+([A-Z_]+)') {
        $stateName = $Matches[1].Trim()
    }

    $qcOut = & $scPath qc $ServiceName 2>&1
    $qcRc = $LASTEXITCODE
    $qcText = ($qcOut -join "`n")
    if ($qcRc -ne 0) {
        return [PSCustomObject]@{
            ServiceName      = $ServiceName
            ObservationState = 'UNKNOWN'
            NativeErrorCode  = $qcRc
            State            = $stateName
            Config           = $null
            RawOutput        = $qcText
            Source           = 'sc.exe qc'
        }
    }

    $binPath = $null; $startType = $null; $svcType = $null; $account = $null
    $deps = New-Object 'System.Collections.Generic.List[string]'
    $inDeps = $false
    foreach ($line in ($qcText -split "`r?`n")) {
        if ($line -match '^\s*BINARY_PATH_NAME\s*:\s*(.+)$') { $binPath = $Matches[1].Trim(); $inDeps = $false; continue }
        if ($line -match '^\s*START_TYPE\s*:\s*(.+)$')       { $startType = $Matches[1].Trim(); $inDeps = $false; continue }
        if ($line -match '^\s*TYPE\s*:\s*(.+)$')             { $svcType = $Matches[1].Trim(); $inDeps = $false; continue }
        if ($line -match '^\s*SERVICE_START_NAME\s*:\s*(.+)$') { $account = $Matches[1].Trim(); $inDeps = $false; continue }
        if ($line -match '^\s*DEPENDENCIES\s*:\s*(.*)$') {
            $inDeps = $true
            $d = $Matches[1].Trim()
            if (-not [string]::IsNullOrWhiteSpace($d)) { $deps.Add($d) }
            continue
        }
        if ($inDeps -and $line -match '^\s{10,}:\s*(.+)$') {
            $d = $Matches[1].Trim()
            if (-not [string]::IsNullOrWhiteSpace($d)) { $deps.Add($d) }
            continue
        }
        if ($line -match '^\s*[A-Z_]+\s*:') { $inDeps = $false }
    }

    $qpOut = & $scPath qprotection $ServiceName 2>&1
    $qpRc = $LASTEXITCODE
    $qpText = ($qpOut -join "`n")
    $launchProt = 'UNKNOWN'
    if ($qpRc -eq 0) {
        if ($qpText -match 'SERVICE_LAUNCH_PROTECTED\s*:\s*(.+)$' -or $qpText -match 'LAUNCH_PROTECTED\s*:\s*(.+)$') {
            $lpRaw = $Matches[1].Trim()
            if ($lpRaw -match 'NONE|^0(\s|$)') { $launchProt = 'None' } else { $launchProt = $lpRaw }
        } elseif ($qpText -match 'NONE') {
            $launchProt = 'None'
        }
    }

    return [PSCustomObject]@{
        ServiceName      = $ServiceName
        ObservationState = 'PRESENT'
        NativeErrorCode  = 0
        State            = $stateName
        Config           = [PSCustomObject]@{
            ServiceName      = $ServiceName
            BinaryPathName   = $binPath
            ServiceStartName = $account
            StartMode        = $startType
            ServiceType      = $svcType
            Dependencies     = $deps.ToArray()
            LaunchProtection = $launchProt
        }
        RawOutput        = $qcText
        Source           = 'sc.exe'
    }
}

function Test-Sc4ServiceConfigMatchesExpected {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$ServiceObservation,
        [Parameter(Mandatory)][string]$ExpectedQualExePath
    )
    $reasons = New-Object 'System.Collections.Generic.List[string]'
    if ($ServiceObservation.ObservationState -ne 'PRESENT' -or $null -eq $ServiceObservation.Config) {
        $reasons.Add("Service observation is not PRESENT with Config (state=$($ServiceObservation.ObservationState)).")
        return [PSCustomObject]@{ Matches = $false; Reasons = $reasons.ToArray() }
    }
    $cfg = $ServiceObservation.Config
    if ($cfg.ServiceName -cne $script:Sc4ExpectedServiceName) {
        $reasons.Add("ServiceName mismatch: '$($cfg.ServiceName)'")
    }
    $expectedBin = '"{0}"' -f ([IO.Path]::GetFullPath($ExpectedQualExePath))
    if ($cfg.BinaryPathName -ne $expectedBin) {
        $reasons.Add("BinaryPathName mismatch: expected '$expectedBin', actual '$($cfg.BinaryPathName)'")
    }
    $acct = if ($null -eq $cfg.ServiceStartName) { '' } else { $cfg.ServiceStartName.Trim() }
    if ($acct -ine $script:Sc4ExpectedServiceAccount -and $acct -ine 'LocalService') {
        $reasons.Add("ServiceStartName mismatch: expected '$($script:Sc4ExpectedServiceAccount)', actual '$acct'")
    }
    $sm = if ($null -eq $cfg.StartMode) { '' } else { $cfg.StartMode.Trim() }
    if ($sm -notmatch '(?i)^(Manual|3\s+DEMAND_START|DEMAND_START)$') {
        $reasons.Add("StartMode mismatch: expected Manual/DEMAND_START, actual '$sm'")
    }
    $st = if ($null -eq $cfg.ServiceType) { '' } else { $cfg.ServiceType.Trim() }
    if ($st -notmatch '(?i)(WIN32_OWN_PROCESS|Own\s*Process|^10\s+)') {
        $reasons.Add("ServiceType mismatch: expected WIN32_OWN_PROCESS, actual '$st'")
    }
    $deps = @($cfg.Dependencies | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($deps.Count -ne 0) {
        $reasons.Add("Dependencies must be empty; found: $($deps -join ', ')")
    }
    $lp = if ($null -eq $cfg.LaunchProtection) { '' } else { $cfg.LaunchProtection.Trim() }
    if ($lp -ine 'None' -and $lp -ne '0') {
        $reasons.Add("LaunchProtection mismatch: expected None, actual '$lp'")
    }
    return [PSCustomObject]@{ Matches = ($reasons.Count -eq 0); Reasons = $reasons.ToArray() }
}

function Test-Sc4OwnedProcessesExited {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$BrokerDir,
        [Parameter(Mandatory)][string]$QualDir,
        [scriptblock]$ProcessAdapter = $null
    )
    if ($null -ne $ProcessAdapter) {
        return (& $ProcessAdapter $BrokerDir $QualDir)
    }
    $brokerNorm = [IO.Path]::GetFullPath($BrokerDir).TrimEnd('\') + '\'
    $qualNorm   = [IO.Path]::GetFullPath($QualDir).TrimEnd('\') + '\'
    try {
        $procs = Get-CimInstance -ClassName Win32_Process -Filter "Name='WorkCtl.ElevationBroker.exe' OR Name='QualDisposableTestSvc.exe'" -ErrorAction Stop
        $active = New-Object 'System.Collections.Generic.List[object]'
        foreach ($p in @($procs)) {
            $ep = $p.ExecutablePath
            if ([string]::IsNullOrWhiteSpace($ep)) {
                # Cannot prove ownership absence if executable path is unreadable for a matching binary name
                return [PSCustomObject]@{ Exited = $false; Verified = $false; ActiveProcesses = @($p.ProcessId); Reason = "Unreadable ExecutablePath for PID $($p.ProcessId) ($($p.Name))" }
            }
            if ($ep.StartsWith($brokerNorm, [StringComparison]::OrdinalIgnoreCase) -or $ep.StartsWith($qualNorm, [StringComparison]::OrdinalIgnoreCase)) {
                $active.Add([PSCustomObject]@{ Pid = $p.ProcessId; Name = $p.Name; Path = $ep })
            }
        }
        return [PSCustomObject]@{
            Exited          = ($active.Count -eq 0)
            Verified        = $true
            ActiveProcesses = $active.ToArray()
            Reason          = if ($active.Count -eq 0) { 'None' } else { "Owned processes still running: $($active.Count)" }
        }
    } catch {
        return [PSCustomObject]@{
            Exited          = $false
            Verified        = $false
            ActiveProcesses = @()
            Reason          = "Process observation failed: $($_.Exception.Message)"
        }
    }
}

# ==============================================================================
# OT-03 / OT-04: STRICT DEPENDENCY-ORDERED, NON-RECURSIVE OWNERSHIP CLEANUP
# ==============================================================================

function Remove-Sc4OwnedDirectoryExact {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$DirPath,
        [Parameter(Mandatory)][object[]]$ExpectedFiles,
        [switch]$AllowCurrentUserOwnerForRehearsal,
        [switch]$AllowLocalServiceWrite
    )
    $result = [ordered]@{
        DirPath      = $DirPath
        Status       = 'UnresolvedOwnership'
        DeletedFiles = @()
        DirDeleted   = $false
        Reasons      = @()
    }
    $reasons = New-Object 'System.Collections.Generic.List[string]'
    if (-not (Test-Path -LiteralPath $DirPath)) {
        $result.Status = 'AlreadyAbsent'
        return [PSCustomObject]$result
    }
    $dirItem = Get-Item -LiteralPath $DirPath -Force
    if (($dirItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        $reasons.Add("Owned directory is a reparse point (refusing cleanup): $DirPath")
        $result.Reasons = $reasons.ToArray()
        return [PSCustomObject]$result
    }
    $trust = Test-Sc4ProtectedPathTrust -Path $DirPath -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal -AllowLocalServiceWrite:$AllowLocalServiceWrite -ContextLabel 'cleanup_dir' -NoThrow
    if (-not $trust.IsTrusted) {
        foreach ($r in $trust.Reasons) { $reasons.Add($r) }
        $result.Reasons = $reasons.ToArray()
        return [PSCustomObject]$result
    }

    $expectedMap = @{}
    foreach ($ef in @($ExpectedFiles)) {
        $expectedMap[$ef.FileName.ToLowerInvariant()] = $ef
    }

    $children = @(Get-ChildItem -LiteralPath $DirPath -Force)
    $verifiedLeafPaths = New-Object 'System.Collections.Generic.List[string]'
    foreach ($child in $children) {
        if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            $reasons.Add("Nested reparse point detected inside owned directory: $($child.FullName)")
            continue
        }
        if ($child.PSIsContainer) {
            $reasons.Add("Unexpected subdirectory inside owned directory: $($child.FullName)")
            continue
        }
        $key = $child.Name.ToLowerInvariant()
        if (-not $expectedMap.ContainsKey($key)) {
            $reasons.Add("Unexpected untracked file inside owned directory: $($child.Name)")
            continue
        }
        $exp = $expectedMap[$key]
        if ([int64]$child.Length -ne [int64]$exp.ExpectedBytes) {
            $reasons.Add("Tracked file size changed ('$($child.Name)'): expected $($exp.ExpectedBytes), actual $($child.Length)")
            continue
        }
        $actualSha = Get-Sc4Sha256Hex -LiteralPath $child.FullName
        if ($actualSha -ne $exp.ExpectedSha256) {
            $reasons.Add("Tracked file SHA-256 changed ('$($child.Name)'): expected $($exp.ExpectedSha256), actual $actualSha")
            continue
        }
        $verifiedLeafPaths.Add($child.FullName)
    }

    if ($reasons.Count -gt 0) {
        $result.Status = 'UnresolvedOwnership'
        $result.Reasons = $reasons.ToArray()
        return [PSCustomObject]$result
    }

    $deleted = New-Object 'System.Collections.Generic.List[string]'
    foreach ($leafPath in $verifiedLeafPaths) {
        [IO.File]::Delete($leafPath)
        $deleted.Add([IO.Path]::GetFileName($leafPath))
    }
    $remaining = @(Get-ChildItem -LiteralPath $DirPath -Force)
    if ($remaining.Count -ne 0) {
        $result.Status = 'UnresolvedOwnership'
        $result.DeletedFiles = $deleted.ToArray()
        $result.Reasons = @("Directory not empty after verified leaf deletions ($($remaining.Count) items remain).")
        return [PSCustomObject]$result
    }
    [IO.Directory]::Delete($DirPath, $false)
    $result.Status = 'Cleaned'
    $result.DeletedFiles = $deleted.ToArray()
    $result.DirDeleted = $true
    return [PSCustomObject]$result
}

function Invoke-Sc4OwnershipCleanup {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Ledger,
        [Parameter(Mandatory)][object]$ExpectedPaths,
        [switch]$AllowCurrentUserOwnerForRehearsal,
        [scriptblock]$ServiceAdapter = $null,
        [scriptblock]$ProcessAdapter = $null,
        [int]$StopTimeoutSeconds = 20
    )
    $report = [ordered]@{
        Completed              = $false
        Status                 = 'Blocked'
        StopReason             = $null
        ServiceObservationInit = $null
        ServiceObservationPost = $null
        ProcessCheck           = $null
        FilesystemTouched      = $false
        DirectoryResults       = [ordered]@{}
    }

    # Step 1: Authoritative tri-state service observation
    $svcObs = Get-Sc4ServiceState -ServiceName $script:Sc4ExpectedServiceName -ServiceAdapter $ServiceAdapter
    $report.ServiceObservationInit = $svcObs

    if ($svcObs.ObservationState -eq 'UNKNOWN') {
        $report.Status = 'UnresolvedServiceState'
        $report.StopReason = "Service state is UNKNOWN (NativeErrorCode=$($svcObs.NativeErrorCode), State=$($svcObs.State)). Halting before touching any filesystem resources."
        return [PSCustomObject]$report
    }

    if ($svcObs.ObservationState -eq 'PRESENT') {
        $expectedExe = Join-Path $ExpectedPaths.QualDir 'QualDisposableTestSvc.exe'
        $cfgCheck = Test-Sc4ServiceConfigMatchesExpected -ServiceObservation $svcObs -ExpectedQualExePath $expectedExe
        if (-not $cfgCheck.Matches) {
            $report.Status = 'ServiceConfigMismatch'
            $report.StopReason = "Service config mismatch: $($cfgCheck.Reasons -join '; '). Halting before stopping/deleting service or touching filesystem."
            return [PSCustomObject]$report
        }

        if ($svcObs.State -eq 'DELETE_PENDING') {
            $report.Status = 'ServiceDeletePending'
            $report.StopReason = 'Service is DELETE_PENDING. Halting before touching any filesystem resources.'
            return [PSCustomObject]$report
        }

        # Step 2: Normal stop if not already STOPPED
        if ($svcObs.State -ne 'STOPPED') {
            if ($null -ne $ServiceAdapter) {
                $null = & $ServiceAdapter 'stop' $script:Sc4ExpectedServiceName $null
            } else {
                $scPath = Join-Path ([Environment]::GetFolderPath('System')) 'sc.exe'
                $null = & $scPath stop $script:Sc4ExpectedServiceName 2>&1
            }
            $deadline = (Get-Date).AddSeconds($StopTimeoutSeconds)
            $stopped = $false
            do {
                $cur = Get-Sc4ServiceState -ServiceName $script:Sc4ExpectedServiceName -ServiceAdapter $ServiceAdapter
                if ($cur.ObservationState -eq 'PRESENT' -and $cur.State -eq 'STOPPED') { $stopped = $true; break }
                if ($cur.ObservationState -eq 'ABSENT') { $stopped = $true; break }
                Start-Sleep -Milliseconds 250
            } while ((Get-Date) -lt $deadline)
            if (-not $stopped) {
                $report.Status = 'ServiceStopTimeout'
                $report.StopReason = 'Service did not reach STOPPED state within timeout. Halting before deleting service or touching filesystem.'
                return [PSCustomObject]$report
            }
        }

        # Step 3: Delete service
        if ($null -ne $ServiceAdapter) {
            $null = & $ServiceAdapter 'delete' $script:Sc4ExpectedServiceName $null
        } else {
            $scPath = Join-Path ([Environment]::GetFolderPath('System')) 'sc.exe'
            $null = & $scPath delete $script:Sc4ExpectedServiceName 2>&1
        }
    }

    # Step 4: Authoritatively verify service ABSENT
    $postSvc = Get-Sc4ServiceState -ServiceName $script:Sc4ExpectedServiceName -ServiceAdapter $ServiceAdapter
    $report.ServiceObservationPost = $postSvc
    if ($postSvc.ObservationState -ne 'ABSENT') {
        $report.Status = if ($postSvc.State -eq 'DELETE_PENDING' -or $postSvc.NativeErrorCode -eq 1072) { 'ServiceDeletePending' } else { 'ServiceNotAbsent' }
        $report.StopReason = "Post-delete service state is '$($postSvc.ObservationState)' (State=$($postSvc.State), NativeErrorCode=$($postSvc.NativeErrorCode)), not ABSENT. Halting before touching any filesystem resources."
        return [PSCustomObject]$report
    }

    # Step 5: Verify all owned processes exited before touching filesystem
    $procCheck = Test-Sc4OwnedProcessesExited -BrokerDir $ExpectedPaths.BrokerDir -QualDir $ExpectedPaths.QualDir -ProcessAdapter $ProcessAdapter
    $report.ProcessCheck = $procCheck
    if (-not $procCheck.Verified -or -not $procCheck.Exited) {
        $report.Status = 'OwnedProcessesActive'
        $report.StopReason = "Owned process exit not verified ($($procCheck.Reason)). Halting before touching any filesystem resources."
        return [PSCustomObject]$report
    }

    # Step 6: Exact non-recursive filesystem cleanup (QualDir, BrokerDir, NonceDir)
    $report.FilesystemTouched = $true
    $qualRes = Remove-Sc4OwnedDirectoryExact -DirPath $ExpectedPaths.QualDir `
        -ExpectedFiles @($Ledger.Resources.QualDir.CreatedFiles) `
        -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal
    $report.DirectoryResults['QualDir'] = $qualRes

    $brokerRes = Remove-Sc4OwnedDirectoryExact -DirPath $ExpectedPaths.BrokerDir `
        -ExpectedFiles @($Ledger.Resources.BrokerDir.CreatedFiles) `
        -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal
    $report.DirectoryResults['BrokerDir'] = $brokerRes

    $nonceExpected = @()
    if ($null -ne $Ledger.Resources.NonceFile -and -not [string]::IsNullOrWhiteSpace($Ledger.Resources.NonceFile.ExpectedSha256)) {
        $nonceExpected = @([PSCustomObject]@{
            FileName       = [IO.Path]::GetFileName($ExpectedPaths.NonceFile)
            ExpectedSha256 = $Ledger.Resources.NonceFile.ExpectedSha256
            ExpectedBytes  = [int64]$Ledger.Resources.NonceFile.ExpectedBytes
        })
    }
    $nonceRes = Remove-Sc4OwnedDirectoryExact -DirPath $ExpectedPaths.NonceDir `
        -ExpectedFiles $nonceExpected `
        -AllowCurrentUserOwnerForRehearsal:$AllowCurrentUserOwnerForRehearsal `
        -AllowLocalServiceWrite
    $report.DirectoryResults['NonceDir'] = $nonceRes

    $allClean = ($qualRes.Status -in @('Cleaned','AlreadyAbsent')) -and
                ($brokerRes.Status -in @('Cleaned','AlreadyAbsent')) -and
                ($nonceRes.Status -in @('Cleaned','AlreadyAbsent'))

    if ($allClean) {
        $report.Completed = $true
        $report.Status = 'CleanedUp'
    } else {
        $report.Completed = $false
        $report.Status = 'UnresolvedOwnership'
        $report.StopReason = 'One or more owned directories had unresolved ownership and were preserved without deletion.'
    }
    return [PSCustomObject]$report
}

Export-ModuleMember -Function @(
    'Get-Sc4ExpectedConstants',
    'Get-Sc4Sha256Hex',
    'Stop-Sc4WithError',
    'Assert-Sc4PathContained',
    'Test-Sc4IsElevatedAdmin',
    'Enter-Sc4OperationLock',
    'Exit-Sc4OperationLock',
    'Write-Sc4AtomicJson',
    'Get-Sc4SealedCandidateManifest',
    'Test-Sc4CandidateInventory',
    'Test-Sc4SafeAccountSid',
    'Test-Sc4ProtectedPathTrust',
    'Test-Sc4AncestorChainTrust',
    'Set-Sc4HardenedDirectoryAcl',
    'New-Sc4ProtectedDirectoryExclusive',
    'Copy-Sc4AndVerifyGroup',
    'Write-Sc4QualificationFixtureManifest',
    'Test-Sc4AuthoritativeLedger',
    'Get-Sc4ServiceState',
    'Test-Sc4ServiceConfigMatchesExpected',
    'Test-Sc4OwnedProcessesExited',
    'Remove-Sc4OwnedDirectoryExact',
    'Invoke-Sc4OwnershipCleanup'
)
