Set-StrictMode -Version Latest

# Authoritative SC.4 production constants (aligned with BrokerProtocolConstants & BrokerNonceStore)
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

function Stop-Sc4WithError {
    param([Parameter(Mandatory)][string]$Code, [Parameter(Mandatory)][string]$Message)
    $ex = New-Object System.InvalidOperationException("[$Code] $Message")
    $ex.Data['Sc4ErrorCode'] = $Code
    throw $ex
}

function Test-Sc4IsElevatedAdmin {
    [CmdletBinding()] param()
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($id)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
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

function Write-Sc4AtomicJson {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LiteralPath,
        [Parameter(Mandatory)][object]$Data,
        [int]$Depth = 12,
        [switch]$SimulateInterruptedWrite
    )
    $parent = Split-Path -Parent $LiteralPath
    if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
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

    if (Test-Path -LiteralPath $LiteralPath -PathType Leaf) {
        [IO.File]::Replace($tmpPath, $LiteralPath, [NullString]::Value, $true)
    } else {
        [IO.File]::Move($tmpPath, $LiteralPath)
    }
}

# ER-01: Explicit manifest-relative path selection (NO PowerShell -or string fallback)
function Resolve-Sc4ManifestRelativePath {
    [CmdletBinding()] param([Parameter(Mandatory)][object]$Entry)
    $hasRel = ($null -ne $Entry.PSObject.Properties['relative_path']) -and (-not [string]::IsNullOrWhiteSpace([string]$Entry.relative_path))
    $hasPath = ($null -ne $Entry.PSObject.Properties['path']) -and (-not [string]::IsNullOrWhiteSpace([string]$Entry.path))

    if (-not $hasRel -and -not $hasPath) {
        Stop-Sc4WithError -Code 'MANIFEST_PATH_MISSING' -Message 'Manifest entry has neither relative_path nor path.'
    }
    if ($hasRel -and $hasPath) {
        $r1 = ([string]$Entry.relative_path).Trim().Replace('\', '/')
        $r2 = ([string]$Entry.path).Trim().Replace('\', '/')
        if (-not $r1.Equals($r2, [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Sc4WithError -Code 'MANIFEST_PATH_AMBIGUOUS' -Message "Conflicting relative_path ('$r1') and path ('$r2')."
        }
    }

    $raw = if ($hasRel) { ([string]$Entry.relative_path).Trim() } else { ([string]$Entry.path).Trim() }
    if ([string]::IsNullOrWhiteSpace($raw)) {
        Stop-Sc4WithError -Code 'MANIFEST_PATH_EMPTY' -Message 'Manifest relative path is empty.'
    }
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
        Stop-Sc4WithError -Code 'INVALID_EXPECTED_ZIP_HASH' -Message 'ExpectedEvidenceZipSha256 must be an explicit 64-hex SHA-256 string (placeholders rejected).'
    }
    if (-not (Test-Path -LiteralPath $EvidenceZipPath -PathType Leaf)) {
        Stop-Sc4WithError -Code 'EVIDENCE_ZIP_MISSING' -Message "Evidence ZIP not found: $EvidenceZipPath"
    }
    $actualZipSha = Get-Sc4Sha256Hex -LiteralPath $EvidenceZipPath
    $expectedZipNorm = $ExpectedEvidenceZipSha256.ToLowerInvariant()
    if ($actualZipSha -ne $expectedZipNorm) {
        Stop-Sc4WithError -Code 'EVIDENCE_ZIP_HASH_MISMATCH' -Message "Evidence ZIP SHA-256 mismatch: actual=$actualZipSha expected=$expectedZipNorm"
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($EvidenceZipPath)
    $manifestBytes = $null
    try {
        $entry = $zip.GetEntry('retained_candidate_manifest.json')
        if ($null -eq $entry) { Stop-Sc4WithError -Code 'SEALED_MANIFEST_MISSING' -Message 'retained_candidate_manifest.json missing from sealed Evidence ZIP.' }
        $ms = New-Object IO.MemoryStream
        try {
            $stream = $entry.Open()
            try { $stream.CopyTo($ms) } finally { $stream.Dispose() }
            $manifestBytes = $ms.ToArray()
        } finally { $ms.Dispose() }
    } finally { $zip.Dispose() }

    $sealedManifestSha = Get-Sc4BytesSha256Hex -Bytes $manifestBytes
    $localManifestPath = Join-Path $CandidateRoot 'retained_candidate_manifest.json'
    if (-not (Test-Path -LiteralPath $localManifestPath -PathType Leaf)) {
        Stop-Sc4WithError -Code 'LOCAL_MANIFEST_MISSING' -Message "Local retained_candidate_manifest.json not found at $localManifestPath"
    }
    $localManifestSha = Get-Sc4Sha256Hex -LiteralPath $localManifestPath
    if ($localManifestSha -ne $sealedManifestSha) {
        Stop-Sc4WithError -Code 'LOCAL_MANIFEST_DIVERGENCE' -Message "Local candidate manifest ($localManifestSha) diverges from sealed archive ($sealedManifestSha)."
    }

    $manifestObj = ([Text.Encoding]::UTF8.GetString($manifestBytes)) | ConvertFrom-Json
    if ($null -eq $manifestObj.files -or $manifestObj.files.Count -eq 0) {
        Stop-Sc4WithError -Code 'MANIFEST_EMPTY' -Message 'Sealed retained_candidate_manifest.json has zero file entries.'
    }

    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $entries = New-Object 'System.Collections.Generic.List[object]'
    foreach ($f in $manifestObj.files) {
        $rel = Resolve-Sc4ManifestRelativePath -Entry $f
        if (-not $seen.Add($rel)) { Stop-Sc4WithError -Code 'MANIFEST_DUPLICATE_PATH' -Message "Duplicate manifest path: '$rel'" }
        $sha = ([string]$f.sha256).Trim().ToLowerInvariant()
        if ($sha -notmatch '^[0-9a-f]{64}$') { Stop-Sc4WithError -Code 'MANIFEST_INVALID_HASH' -Message "Invalid SHA-256 for '$rel'" }
        $sizeVal = [int64]$f.bytes
        if ($sizeVal -lt 0) { Stop-Sc4WithError -Code 'MANIFEST_INVALID_SIZE' -Message "Negative byte size for '$rel'" }
        $entries.Add([PSCustomObject]@{
            RelativePath = $rel; Bytes = $sizeVal; Sha256 = $sha
            Group = ($rel.Split('/')[0]); FileName = ($rel.Split('/')[-1])
        }) | Out-Null
    }

    return [PSCustomObject]@{
        EvidenceZipPath = [IO.Path]::GetFullPath($EvidenceZipPath); EvidenceZipSha256 = $actualZipSha
        SealedManifestSha = $sealedManifestSha; CandidateRoot = [IO.Path]::GetFullPath($CandidateRoot)
        Entries = $entries.ToArray()
    }
}

function Test-Sc4CandidateInventory {
    [CmdletBinding()] param([Parameter(Mandatory)][object]$SealedManifest)
    $root = $SealedManifest.CandidateRoot
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        Stop-Sc4WithError -Code 'CANDIDATE_ROOT_MISSING' -Message "Candidate root not found: $root"
    }
    if (((Get-Item -LiteralPath $root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        Stop-Sc4WithError -Code 'CANDIDATE_REPARSE_POINT' -Message "Candidate root is a reparse point: $root"
    }

    $expectedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $brokerCount = 0; $qualCount = 0; $totalBytes = [int64]0

    foreach ($e in $SealedManifest.Entries) {
        [void]$expectedSet.Add($e.RelativePath)
        $fullPath = Assert-Sc4PathContained -RootDir $root -CandidatePath (Join-Path $root ($e.RelativePath.Replace('/', '\')))
        $cur = $fullPath
        while ($cur.Length -ge $root.Length) {
            if (Test-Path -LiteralPath $cur) {
                if (((Get-Item -LiteralPath $cur -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                    Stop-Sc4WithError -Code 'CANDIDATE_REPARSE_POINT' -Message "Reparse point in candidate path: $cur"
                }
            }
            $parent = Split-Path -Parent $cur
            if ([string]::IsNullOrEmpty($parent) -or $parent -eq $cur) { break }
            $cur = $parent
        }
        if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) {
            Stop-Sc4WithError -Code 'CANDIDATE_FILE_MISSING' -Message "Missing candidate file: $($e.RelativePath)"
        }
        $fi = Get-Item -LiteralPath $fullPath -Force
        if ($fi.Length -ne $e.Bytes) { Stop-Sc4WithError -Code 'CANDIDATE_SIZE_MISMATCH' -Message "Size mismatch for $($e.RelativePath)" }
        $actualSha = Get-Sc4Sha256Hex -LiteralPath $fullPath
        if ($actualSha -ne $e.Sha256) { Stop-Sc4WithError -Code 'CANDIDATE_HASH_MISMATCH' -Message "SHA-256 mismatch for $($e.RelativePath)" }
        $totalBytes += $fi.Length
        if ($e.Group -eq 'elevation_broker') { $brokerCount++ }
        if ($e.Group -eq 'qual_disposable_svc') { $qualCount++ }
    }
    if ($brokerCount -eq 0) { Stop-Sc4WithError -Code 'BROKER_INVENTORY_EMPTY' -Message 'Zero elevation_broker files in manifest.' }
    if ($qualCount -lt 4) { Stop-Sc4WithError -Code 'QUAL_INVENTORY_INCOMPLETE' -Message "Expected 4 qual_disposable_svc files, found $qualCount." }

    foreach ($af in (Get-ChildItem -LiteralPath $root -Recurse -File -Force)) {
        $rel = $af.FullName.Substring($root.TrimEnd('\').Length + 1).Replace('\', '/')
        if ($rel -eq 'retained_candidate_manifest.json') { continue }
        if (-not $expectedSet.Contains($rel)) {
            Stop-Sc4WithError -Code 'CANDIDATE_UNEXPECTED_FILE' -Message "Unexpected file in candidate directory: $rel"
        }
    }

    return [PSCustomObject]@{
        VerifiedFileCount = $SealedManifest.Entries.Count; BrokerFileCount = $brokerCount
        QualFileCount = $qualCount; TotalBytes = $totalBytes
    }
}

# ER-02: SID-based individual-right ACL & reparse-point trust verification (matching BrokerDeploymentTrustHardening.cs)
function Test-Sc4AclRuleGrantsMutation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Security.AccessControl.FileSystemAccessRule]$Rule,
        [Parameter(Mandatory)][bool]$IsDirectory
    )
    if ($Rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow) {
        return [PSCustomObject]@{ GrantsMutation = $false; Reasons = @(); IsInherited = $Rule.IsInherited }
    }
    $rawMask = [int64][uint32]$Rule.FileSystemRights
    $reasons = New-Object 'System.Collections.Generic.List[string]'

    # Individual atomic mutation-relevant bits (NEVER composite Modify/FullControl overlap!)
    if (($rawMask -band 0x00000002) -ne 0) { $reasons.Add($(if ($IsDirectory) { 'CreateFiles(0x2)' } else { 'WriteData(0x2)' })) | Out-Null }
    if (($rawMask -band 0x00000004) -ne 0) { $reasons.Add($(if ($IsDirectory) { 'CreateDirectories(0x4)' } else { 'AppendData(0x4)' })) | Out-Null }
    if (($rawMask -band 0x00000010) -ne 0) { $reasons.Add('WriteExtendedAttributes(0x10)') | Out-Null }
    if (($rawMask -band 0x00000040) -ne 0) { $reasons.Add('DeleteSubdirectoriesAndFiles(0x40)') | Out-Null }
    if (($rawMask -band 0x00000100) -ne 0) { $reasons.Add('WriteAttributes(0x100)') | Out-Null }
    if (($rawMask -band 0x00010000) -ne 0) { $reasons.Add('Delete(0x10000)') | Out-Null }
    if (($rawMask -band 0x00040000) -ne 0) { $reasons.Add('ChangePermissions(0x40000)') | Out-Null }
    if (($rawMask -band 0x00080000) -ne 0) { $reasons.Add('TakeOwnership(0x80000)') | Out-Null }
    if (($rawMask -band 0x10000000) -ne 0) { $reasons.Add('GenericAll(0x10000000)') | Out-Null }
    if (($rawMask -band 0x40000000) -ne 0) { $reasons.Add('GenericWrite(0x40000000)') | Out-Null }

    return [PSCustomObject]@{ GrantsMutation = ($reasons.Count -gt 0); Reasons = $reasons.ToArray(); IsInherited = $Rule.IsInherited }
}

function Test-Sc4ProtectedPathTrust {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$TargetPath,
        [string]$ContainmentRoot = '',
        [string[]]$AdditionalTrustedOwnerSids = @(),
        [string[]]$AdditionalTrustedWriteSids = @()
    )
    if (-not (Test-Path -LiteralPath $TargetPath)) {
        Stop-Sc4WithError -Code 'TRUST_PATH_MISSING' -Message "Protected path does not exist: $TargetPath"
    }

    $trustedOwners = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    @($script:SidLocalSystem, $script:SidBuiltinAdmins, $script:SidTrustedInstaller) | ForEach-Object { [void]$trustedOwners.Add($_) }
    foreach ($s in $AdditionalTrustedOwnerSids) { if (-not [string]::IsNullOrWhiteSpace($s)) { [void]$trustedOwners.Add($s) } }

    $trustedWriters = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    @($script:SidLocalSystem, $script:SidBuiltinAdmins, $script:SidTrustedInstaller, $script:SidCreatorOwner) | ForEach-Object { [void]$trustedWriters.Add($_) }
    foreach ($s in $AdditionalTrustedWriteSids) { if (-not [string]::IsNullOrWhiteSpace($s)) { [void]$trustedWriters.Add($s) } }

    $fullTarget = [IO.Path]::GetFullPath($TargetPath)
    $stopRoot = if ([string]::IsNullOrWhiteSpace($ContainmentRoot)) { '' } else { [IO.Path]::GetFullPath($ContainmentRoot).TrimEnd('\') }

    $checkedSegments = New-Object 'System.Collections.Generic.List[object]'
    $cur = $fullTarget
    while (-not [string]::IsNullOrEmpty($cur) -and (Test-Path -LiteralPath $cur)) {
        $item = Get-Item -LiteralPath $cur -Force
        $isDir = $item.PSIsContainer
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Stop-Sc4WithError -Code 'TRUST_REPARSE_POINT_DETECTED' -Message "Reparse point detected in protected path chain: $cur"
        }

        $acl = Get-Acl -LiteralPath $cur
        $ownerSidObj = $acl.GetOwner([Security.Principal.SecurityIdentifier])
        $ownerSid = if ($null -ne $ownerSidObj) { $ownerSidObj.Value } else { '' }
        if (-not $trustedOwners.Contains($ownerSid)) {
            $errCode = if ($cur.Equals($fullTarget, [StringComparison]::OrdinalIgnoreCase)) { 'TRUST_UNEXPECTED_OWNER' } else { 'TRUST_UNTRUSTED_ANCESTOR_OWNER' }
            Stop-Sc4WithError -Code $errCode -Message "Untrusted owner SID '$ownerSid' on '$cur'."
        }

        $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        $readOnlySids = New-Object 'System.Collections.Generic.List[string]'
        foreach ($r in $rules) {
            $sidVal = $r.IdentityReference.Value
            $eval = Test-Sc4AclRuleGrantsMutation -Rule $r -IsDirectory $isDir
            if ($eval.GrantsMutation) {
                if (-not $trustedWriters.Contains($sidVal)) {
                    $errCode = if ($cur.Equals($fullTarget, [StringComparison]::OrdinalIgnoreCase)) { 'TRUST_NON_ADMIN_WRITABLE' } else { 'TRUST_UNTRUSTED_ANCESTOR_WRITABLE' }
                    $inhLabel = if ($eval.IsInherited) { 'inherited' } else { 'explicit' }
                    Stop-Sc4WithError -Code $errCode -Message "Non-administrative SID '$sidVal' has $inhLabel mutation rights [$($eval.Reasons -join ', ')] on '$cur'."
                }
            } elseif ($r.AccessControlType -eq [Security.AccessControl.AccessControlType]::Allow) {
                $readOnlySids.Add($sidVal) | Out-Null
            }
        }

        $checkedSegments.Add([PSCustomObject]@{
            Path = $cur; OwnerSid = $ownerSid; IsDirectory = $isDir
            ReadOnlySids = ($readOnlySids | Select-Object -Unique)
        }) | Out-Null

        if (-not [string]::IsNullOrEmpty($stopRoot) -and $cur.TrimEnd('\').Equals($stopRoot, [StringComparison]::OrdinalIgnoreCase)) { break }
        $parent = Split-Path -Parent $cur
        if ([string]::IsNullOrEmpty($parent) -or $parent -eq $cur) { break }
        $cur = $parent
    }
    return [PSCustomObject]@{ TargetPath = $fullTarget; Verified = $true; CheckedSegments = $checkedSegments.ToArray() }
}

# ER-03: Copy from sealed manifest and verify EVERY destination file against sealed expected hashes
function Copy-Sc4VerifiedGroup {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$SealedManifest,
        [Parameter(Mandatory)][string]$GroupName,
        [Parameter(Mandatory)][string]$DestinationDir,
        [int]$SimulateInterruptAfterFiles = 0
    )
    $groupEntries = @($SealedManifest.Entries | Where-Object { $_.Group -eq $GroupName })
    if ($groupEntries.Count -eq 0) { Stop-Sc4WithError -Code 'GROUP_EMPTY' -Message "No manifest entries for '$GroupName'." }
    if (-not (Test-Path -LiteralPath $DestinationDir -PathType Container)) {
        Stop-Sc4WithError -Code 'DEST_DIR_MISSING' -Message "Destination directory does not exist: $DestinationDir"
    }

    $copied = New-Object 'System.Collections.Generic.List[object]'
    $count = 0
    foreach ($e in $groupEntries) {
        if ($SimulateInterruptAfterFiles -gt 0 -and $count -ge $SimulateInterruptAfterFiles) {
            Stop-Sc4WithError -Code 'SIMULATED_COPY_INTERRUPTION' -Message "Simulated interrupted copy into $DestinationDir after $count of $($groupEntries.Count) files."
        }
        $srcPath = Assert-Sc4PathContained -RootDir $SealedManifest.CandidateRoot -CandidatePath (Join-Path $SealedManifest.CandidateRoot ($e.RelativePath.Replace('/', '\')))
        $dstPath = Assert-Sc4PathContained -RootDir $DestinationDir -CandidatePath (Join-Path $DestinationDir $e.FileName)
        Copy-Item -LiteralPath $srcPath -Destination $dstPath -Force
        $count++
        $copied.Add([PSCustomObject]@{ FileName = $e.FileName; Destination = $dstPath; ExpectedBytes = $e.Bytes; ExpectedSha256 = $e.Sha256 }) | Out-Null
    }
    return $copied.ToArray()
}

function Test-Sc4DeployedGroupMatchesSealed {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$SealedManifest,
        [Parameter(Mandatory)][string]$GroupName,
        [Parameter(Mandatory)][string]$DestinationDir,
        [string[]]$AllowedExtraFileNames = @()
    )
    $groupEntries = @($SealedManifest.Entries | Where-Object { $_.Group -eq $GroupName })
    if (-not (Test-Path -LiteralPath $DestinationDir -PathType Container)) {
        Stop-Sc4WithError -Code 'DEPLOYED_DIR_MISSING' -Message "Deployed directory missing: $DestinationDir"
    }

    $expectedMap = @{}
    foreach ($e in $groupEntries) {
        $expectedMap[$e.FileName.ToLowerInvariant()] = $e
        $dstPath = Assert-Sc4PathContained -RootDir $DestinationDir -CandidatePath (Join-Path $DestinationDir $e.FileName)
        if (-not (Test-Path -LiteralPath $dstPath -PathType Leaf)) {
            Stop-Sc4WithError -Code 'DEPLOYED_FILE_MISSING' -Message "Expected deployed file missing in ${DestinationDir}: $($e.FileName)"
        }
        $it = Get-Item -LiteralPath $dstPath -Force
        if (($it.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Stop-Sc4WithError -Code 'DEPLOYED_REPARSE_POINT' -Message "Deployed file is a reparse point: $dstPath"
        }
        if ($it.Length -ne $e.Bytes) {
            Stop-Sc4WithError -Code 'DEPLOYED_SIZE_MISMATCH' -Message "Deployed file size mismatch for $($e.FileName): actual=$($it.Length) expected=$($e.Bytes)"
        }
        $actualSha = Get-Sc4Sha256Hex -LiteralPath $dstPath
        if ($actualSha -ne $e.Sha256) {
            Stop-Sc4WithError -Code 'DEPLOYED_HASH_MISMATCH' -Message "Deployed file SHA-256 mismatch for $($e.FileName): actual=$actualSha expected=$($e.Sha256)"
        }
    }

    $allowedExtraSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($a in $AllowedExtraFileNames) { [void]$allowedExtraSet.Add($a) }

    foreach ($ai in (Get-ChildItem -LiteralPath $DestinationDir -Force)) {
        if ($ai.PSIsContainer) { Stop-Sc4WithError -Code 'DEPLOYED_UNEXPECTED_SUBDIR' -Message "Unexpected subdirectory in ${DestinationDir}: $($ai.Name)" }
        if (-not $expectedMap.ContainsKey($ai.Name.ToLowerInvariant()) -and -not $allowedExtraSet.Contains($ai.Name)) {
            Stop-Sc4WithError -Code 'DEPLOYED_UNEXPECTED_FILE' -Message "Unexpected file in ${DestinationDir}: $($ai.Name)"
        }
    }
    return [PSCustomObject]@{ DestinationDir = [IO.Path]::GetFullPath($DestinationDir); GroupName = $GroupName; VerifiedFiles = $groupEntries.Count; Verified = $true }
}

function Write-Sc4QualificationFixtureManifest {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$SealedManifest,
        [Parameter(Mandatory)][string]$QualDir,
        [Parameter(Mandatory)][string]$BrokerDir
    )
    # ER-03: Verify ALL deployed qualification files against sealed hashes FIRST; NEVER promote destination hashes blindly!
    [void](Test-Sc4DeployedGroupMatchesSealed -SealedManifest $SealedManifest -GroupName 'qual_disposable_svc' -DestinationDir $QualDir)

    $qualEntries = @($SealedManifest.Entries | Where-Object { $_.Group -eq 'qual_disposable_svc' })
    $exeEntry = $qualEntries | Where-Object { $_.FileName -eq 'QualDisposableTestSvc.exe' } | Select-Object -First 1
    if ($null -eq $exeEntry) { Stop-Sc4WithError -Code 'QUAL_EXE_NOT_IN_MANIFEST' -Message 'QualDisposableTestSvc.exe not in sealed manifest.' }

    $requiredFiles = [ordered]@{}
    foreach ($e in ($qualEntries | Sort-Object FileName)) { $requiredFiles[$e.FileName] = $e.Sha256 }

    $exeFullPath = [IO.Path]::GetFullPath((Join-Path $QualDir 'QualDisposableTestSvc.exe'))
    $fixtureManifest = [ordered]@{
        SchemaVersion            = '1.0'
        ServiceName              = $script:AuthServiceName
        CanonicalExecutablePath  = $exeFullPath
        ExpectedExecutableSha256 = $exeEntry.Sha256
        RequiredServiceAccount   = $script:AuthServiceAccount
        RequiredStartupType      = $script:AuthStartupType
        RequiredServiceType      = $script:AuthServiceType
        RequiredLaunchProtection = $script:AuthLaunchProtection
        RequiredFilesSha256      = $requiredFiles
    }
    $manifestPath = Join-Path $BrokerDir $script:FixtureManifestName
    Write-Sc4AtomicJson -LiteralPath $manifestPath -Data $fixtureManifest
    return [PSCustomObject]@{ ManifestPath = $manifestPath; Manifest = $fixtureManifest }
}

# ER-05: Atomic Ownership Ledger
function Initialize-Sc4OwnershipLedger {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LedgerPath,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][string]$Mode,
        [Parameter(Mandatory)][hashtable]$PlannedResources
    )
    $now = (Get-Date).ToUniversalTime().ToString('o')
    $resources = [ordered]@{}
    foreach ($k in $PlannedResources.Keys) {
        $r = $PlannedResources[$k]
        $resources[$k] = [ordered]@{
            Kind             = $r.Kind
            PathOrName       = $r.PathOrName
            State            = 'Planned'
            OwnedByRunId     = $null
            PositiveIdentity = $r.PositiveIdentity
            ServiceLifecycle = $null
            UpdatedUtc       = $now
            Notes            = 'Initialized before mutation'
        }
    }
    $ledger = [ordered]@{
        SchemaVersion = $script:LedgerSchemaVer; RunId = $RunId; Mode = $Mode
        CreatedUtc = $now; UpdatedUtc = $now; Resources = $resources
    }
    Write-Sc4AtomicJson -LiteralPath $LedgerPath -Data $ledger
    return $ledger
}

function Update-Sc4OwnershipResource {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LedgerPath,
        [Parameter(Mandatory)][string]$ResourceKey,
        [Parameter(Mandatory)][string]$State,
        [string]$OwnedByRunId = '',
        [string]$Notes = '',
        [hashtable]$ServiceLifecycle = $null,
        [switch]$SimulateInterruptedWrite
    )
    if ($script:ValidLedgerStates -notcontains $State) {
        Stop-Sc4WithError -Code 'INVALID_LEDGER_STATE' -Message "Invalid ownership ledger state: '$State'"
    }
    if (-not (Test-Path -LiteralPath $LedgerPath -PathType Leaf)) {
        Stop-Sc4WithError -Code 'LEDGER_MISSING' -Message "Ownership ledger not found: $LedgerPath"
    }
    $ledger = Get-Content -LiteralPath $LedgerPath -Raw | ConvertFrom-Json
    $res = $ledger.Resources.$ResourceKey
    if ($null -eq $res) { Stop-Sc4WithError -Code 'LEDGER_RESOURCE_UNKNOWN' -Message "Resource key '$ResourceKey' not found in ledger." }
    $now = (Get-Date).ToUniversalTime().ToString('o')
    $res.State = $State
    if (-not [string]::IsNullOrWhiteSpace($OwnedByRunId)) { $res.OwnedByRunId = $OwnedByRunId }
    if (-not [string]::IsNullOrWhiteSpace($Notes)) { $res.Notes = $Notes }
    if ($null -ne $ServiceLifecycle) { $res.ServiceLifecycle = $ServiceLifecycle }
    $res.UpdatedUtc = $now
    $ledger.UpdatedUtc = $now
    Write-Sc4AtomicJson -LiteralPath $LedgerPath -Data $ledger -SimulateInterruptedWrite:$SimulateInterruptedWrite
    return $ledger
}

# ER-04: Cross-Session Run Context
function Write-Sc4RunContext {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$ContextPath, [Parameter(Mandatory)][hashtable]$ContextData)
    $ContextData['SchemaVersion'] = $script:RunContextSchemaVer
    $ContextData['UpdatedUtc'] = (Get-Date).ToUniversalTime().ToString('o')
    Write-Sc4AtomicJson -LiteralPath $ContextPath -Data $ContextData
}

function Read-Sc4RunContext {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$ContextPath,
        [Parameter(Mandatory)][ValidateSet('Production','Rehearsal')][string]$ExpectedMode,
        [string]$RehearsalScratchRoot = ''
    )
    if (-not (Test-Path -LiteralPath $ContextPath -PathType Leaf)) {
        Stop-Sc4WithError -Code 'RUN_CONTEXT_MISSING' -Message "Run context not found: $ContextPath"
    }
    $ctx = Get-Content -LiteralPath $ContextPath -Raw | ConvertFrom-Json
    if ($ctx.SchemaVersion -ne $script:RunContextSchemaVer) { Stop-Sc4WithError -Code 'RUN_CONTEXT_SCHEMA_MISMATCH' -Message "Unsupported schema: $($ctx.SchemaVersion)" }
    if ($ctx.Mode -ne $ExpectedMode) { Stop-Sc4WithError -Code 'RUN_CONTEXT_MODE_MISMATCH' -Message "Context mode '$($ctx.Mode)' != '$ExpectedMode'." }
    if ($ctx.ServiceName -ne $script:AuthServiceName) { Stop-Sc4WithError -Code 'RUN_CONTEXT_SERVICE_MISMATCH' -Message "Non-authoritative service '$($ctx.ServiceName)'." }

    if ($ExpectedMode -eq 'Production') {
        if ($ctx.BrokerDir -ne $script:AuthBrokerDir -or $ctx.QualDir -ne $script:AuthQualDir -or
            $ctx.NonceDir -ne $script:AuthNonceDir -or $ctx.NonceFile -ne $script:AuthNonceFile) {
            Stop-Sc4WithError -Code 'RUN_CONTEXT_UNTRUSTED_PRODUCTION_PATH' -Message 'Production context paths do not match hardcoded authoritative protected paths.'
        }
    } else {
        if ([string]::IsNullOrWhiteSpace($RehearsalScratchRoot)) {
            Stop-Sc4WithError -Code 'REHEARSAL_SCRATCH_ROOT_REQUIRED' -Message 'RehearsalScratchRoot required for rehearsal context containment.'
        }
        [void](Assert-Sc4PathContained -RootDir $RehearsalScratchRoot -CandidatePath $ctx.BrokerDir)
        [void](Assert-Sc4PathContained -RootDir $RehearsalScratchRoot -CandidatePath $ctx.QualDir)
        [void](Assert-Sc4PathContained -RootDir $RehearsalScratchRoot -CandidatePath $ctx.NonceDir)
        [void](Assert-Sc4PathContained -RootDir $RehearsalScratchRoot -CandidatePath $ctx.OwnershipLedgerPath)
    }
    return $ctx
}

function Invoke-Sc4ServiceRegister {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Production','Rehearsal')][string]$Mode,
        [Parameter(Mandatory)][string]$ServiceName,
        [Parameter(Mandatory)][string]$ExecutablePath,
        [Parameter(Mandatory)][string]$RunId,
        [string]$SimulatedScmStatePath = '',
        [switch]$SimulateFailure
    )
    if ($Mode -eq 'Rehearsal') {
        if ($SimulateFailure) { Stop-Sc4WithError -Code 'CONTROLLED_SERVICE_CREATE_FAILED' -Message "Simulated controlled service creation failure for '$ServiceName'." }
        if (Test-Path -LiteralPath $SimulatedScmStatePath -PathType Leaf) { Stop-Sc4WithError -Code 'SERVICE_ALREADY_EXISTS' -Message "Controlled service state already exists at $SimulatedScmStatePath" }
        $svcState = [ordered]@{
            ServiceName = $ServiceName; BinaryPath = "`"$ExecutablePath`""; ServiceAccount = $script:AuthServiceAccount
            StartupType = $script:AuthStartupType; ServiceType = $script:AuthServiceType
            State = 'Stopped'; OwnedByRunId = $RunId; CreatedUtc = (Get-Date).ToUniversalTime().ToString('o'); DeletePending = $false
        }
        Write-Sc4AtomicJson -LiteralPath $SimulatedScmStatePath -Data $svcState
        return $svcState
    }
    $binPathArg = "`"$ExecutablePath`""
    & sc.exe create $ServiceName binPath= $binPathArg start= demand obj= "NT AUTHORITY\LocalService" type= own DisplayName= "WorkCtl SC.4 Disposable Qualification Service" | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-Sc4WithError -Code 'SC_CREATE_FAILED' -Message "sc.exe create $ServiceName failed (rc=$LASTEXITCODE)." }
    $cim = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction Stop
    if ($null -eq $cim -or $cim.PathName -ne $binPathArg) { Stop-Sc4WithError -Code 'SC_VERIFY_FAILED' -Message "CIM verification failed for $ServiceName." }
    return [ordered]@{ ServiceName = $cim.Name; BinaryPath = $cim.PathName; ServiceAccount = $cim.StartName; StartupType = $cim.StartMode; State = $cim.State; OwnedByRunId = $RunId }
}

function Get-Sc4ServiceState {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('Production','Rehearsal')][string]$Mode,
        [Parameter(Mandatory)][string]$ServiceName,
        [string]$SimulatedScmStatePath = ''
    )
    if ($Mode -eq 'Rehearsal') {
        if (-not (Test-Path -LiteralPath $SimulatedScmStatePath -PathType Leaf)) {
            return [PSCustomObject]@{ Exists = $false; ServiceName = $ServiceName; State = 'Absent'; DeletePending = $false; BinaryPath = $null; OwnedByRunId = $null }
        }
        $obj = Get-Content -LiteralPath $SimulatedScmStatePath -Raw | ConvertFrom-Json
        return [PSCustomObject]@{ Exists = $true; ServiceName = $obj.ServiceName; State = $obj.State; DeletePending = [bool]$obj.DeletePending; BinaryPath = $obj.BinaryPath; OwnedByRunId = $obj.OwnedByRunId }
    }
    & sc.exe query $ServiceName | Out-Null
    if ($LASTEXITCODE -eq 1060) {
        return [PSCustomObject]@{ Exists = $false; ServiceName = $ServiceName; State = 'Absent'; DeletePending = $false; BinaryPath = $null; OwnedByRunId = $null }
    }
    $cim = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction SilentlyContinue
    if ($null -eq $cim) {
        return [PSCustomObject]@{ Exists = $false; ServiceName = $ServiceName; State = 'Absent'; DeletePending = $false; BinaryPath = $null; OwnedByRunId = $null }
    }
    return [PSCustomObject]@{ Exists = $true; ServiceName = $cim.Name; State = $cim.State; DeletePending = $false; BinaryPath = $cim.PathName; OwnedByRunId = $null }
}

function Invoke-Sc4OwnershipCleanup {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LedgerPath,
        [Parameter(Mandatory)][string]$RunId,
        [Parameter(Mandatory)][ValidateSet('Production','Rehearsal')][string]$Mode,
        [string]$ContainmentRoot = '',
        [string]$SimulatedScmStatePath = '',
        [switch]$SimulateInterruptedCleanup,
        [switch]$SimulateServiceDeletePending
    )
    if (-not (Test-Path -LiteralPath $LedgerPath -PathType Leaf)) { Stop-Sc4WithError -Code 'LEDGER_MISSING' -Message "Ownership ledger missing: $LedgerPath" }
    $ledger = Get-Content -LiteralPath $LedgerPath -Raw | ConvertFrom-Json
    if ($ledger.RunId -ne $RunId) { Stop-Sc4WithError -Code 'LEDGER_RUNID_MISMATCH' -Message "Ledger RunId mismatch." }

    $unresolved = New-Object 'System.Collections.Generic.List[string]'
    $cleaned = New-Object 'System.Collections.Generic.List[string]'
    $preserved = New-Object 'System.Collections.Generic.List[string]'

    if ($null -ne $ledger.Resources.PSObject.Properties['Service']) {
        $svcRes = $ledger.Resources.Service; $svcName = $svcRes.PathOrName
        if ($svcRes.State -eq 'PreExistingUntouched') {
            $preserved.Add("Service:$svcName(PreExistingUntouched)") | Out-Null
        } elseif ($svcRes.State -eq 'CleanupVerified' -or $svcRes.State -eq 'Planned') {
            $st = Get-Sc4ServiceState -Mode $Mode -ServiceName $svcName -SimulatedScmStatePath $SimulatedScmStatePath
            if (-not $st.Exists) {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupVerified' -Notes 'Verified absent.')
                $cleaned.Add("Service:$svcName") | Out-Null
            } else {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'UnresolvedOwnership' -Notes 'Exists despite Planned/CleanupVerified; preserved.')
                $unresolved.Add("Service:$svcName") | Out-Null
            }
        } elseif ($svcRes.State -in @('CreationAttempted','CreationFailed','UnresolvedOwnership') -or $svcRes.OwnedByRunId -ne $RunId) {
            $st = Get-Sc4ServiceState -Mode $Mode -ServiceName $svcName -SimulatedScmStatePath $SimulatedScmStatePath
            if ($st.Exists) {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'UnresolvedOwnership' -Notes "State '$($svcRes.State)' is not verified ownership; preserved.")
                $unresolved.Add("Service:$svcName") | Out-Null
            } else {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupVerified' -Notes 'Absent after unverified creation.')
                $cleaned.Add("Service:$svcName") | Out-Null
            }
        } elseif ($svcRes.State -in @('CreationVerified','CleanupPending')) {
            $lc = [ordered]@{ StopRequested = $false; StoppedObserved = $false; DeleteRequested = $false; ServiceAbsentVerified = $false }
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupPending' -ServiceLifecycle $lc -Notes 'Starting verified service cleanup.')
            $st = Get-Sc4ServiceState -Mode $Mode -ServiceName $svcName -SimulatedScmStatePath $SimulatedScmStatePath
            if (-not $st.Exists) {
                $lc.StoppedObserved = $true; $lc.ServiceAbsentVerified = $true
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupVerified' -ServiceLifecycle $lc -Notes 'Already absent.')
                $cleaned.Add("Service:$svcName") | Out-Null
            } elseif ($st.BinaryPath -ne $svcRes.PositiveIdentity) {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'UnresolvedOwnership' -Notes "BinaryPath mismatch; preserved.")
                $unresolved.Add("Service:$svcName") | Out-Null
            } elseif ($Mode -eq 'Rehearsal') {
                $lc.StopRequested = $true; $lc.StoppedObserved = $true; $lc.DeleteRequested = $true
                if ($SimulateServiceDeletePending) {
                    $obj = Get-Content -LiteralPath $SimulatedScmStatePath -Raw | ConvertFrom-Json
                    $obj.DeletePending = $true
                    Write-Sc4AtomicJson -LiteralPath $SimulatedScmStatePath -Data $obj
                    [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupPending' -ServiceLifecycle $lc -Notes 'Delete pending; NOT complete.')
                    $unresolved.Add("Service:$svcName(DeletePending)") | Out-Null
                } else {
                    Remove-Item -LiteralPath $SimulatedScmStatePath -Force
                    $post = Get-Sc4ServiceState -Mode 'Rehearsal' -ServiceName $svcName -SimulatedScmStatePath $SimulatedScmStatePath
                    if (-not $post.Exists) {
                        $lc.ServiceAbsentVerified = $true
                        [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupVerified' -ServiceLifecycle $lc -Notes 'Deleted & absence verified.')
                        $cleaned.Add("Service:$svcName") | Out-Null
                    } else { $unresolved.Add("Service:$svcName") | Out-Null }
                }
            } else {
                if ($st.State -ne 'Stopped') {
                    $lc.StopRequested = $true; & sc.exe stop $svcName | Out-Null
                    $dl = (Get-Date).AddSeconds(15)
                    while ((Get-Date) -lt $dl) {
                        Start-Sleep -Milliseconds 300
                        $c = Get-Sc4ServiceState -Mode 'Production' -ServiceName $svcName
                        if (-not $c.Exists -or $c.State -eq 'Stopped') { $lc.StoppedObserved = $true; break }
                    }
                } else { $lc.StoppedObserved = $true }
                if (-not $lc.StoppedObserved) {
                    [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupPending' -ServiceLifecycle $lc -Notes 'Did not stop.')
                    $unresolved.Add("Service:$svcName(NotStopped)") | Out-Null
                } else {
                    $lc.DeleteRequested = $true; & sc.exe delete $svcName | Out-Null; Start-Sleep -Milliseconds 400
                    $post = Get-Sc4ServiceState -Mode 'Production' -ServiceName $svcName
                    if (-not $post.Exists) {
                        $lc.ServiceAbsentVerified = $true
                        [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupVerified' -ServiceLifecycle $lc -Notes 'Deleted & rc=1060 verified.')
                        $cleaned.Add("Service:$svcName") | Out-Null
                    } else {
                        [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey 'Service' -State 'CleanupPending' -ServiceLifecycle $lc -Notes 'Delete pending; not complete.')
                        $unresolved.Add("Service:$svcName(DeletePending)") | Out-Null
                    }
                }
            }
        }
    }

    $cleanedDirCount = 0
    foreach ($dk in @('NonceFile','QualDir','BrokerDir','NonceDir')) {
        if ($null -eq $ledger.Resources.PSObject.Properties[$dk]) { continue }
        $res = $ledger.Resources.$dk; $target = $res.PathOrName
        if ($res.State -eq 'PreExistingUntouched') { $preserved.Add("${dk}:${target}(PreExistingUntouched)") | Out-Null; continue }
        if ($res.State -eq 'CleanupVerified') { $cleaned.Add("${dk}:${target}") | Out-Null; continue }
        if ($res.State -eq 'Planned') {
            if (-not (Test-Path -LiteralPath $target)) {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupVerified' -Notes 'Never created; absent.')
                $cleaned.Add("${dk}:${target}") | Out-Null
            } else {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes 'Exists despite Planned; preserved.')
                $unresolved.Add("${dk}:${target}") | Out-Null
            }
            continue
        }
        if ($res.State -in @('CreationAttempted','CreationFailed','UnresolvedOwnership') -or $res.OwnedByRunId -ne $RunId) {
            if (Test-Path -LiteralPath $target) {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes "State '$($res.State)' lacks verified ownership; preserved.")
                $unresolved.Add("${dk}:${target}") | Out-Null
            } else {
                [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupVerified' -Notes 'Confirmed absent.')
                $cleaned.Add("${dk}:${target}") | Out-Null
            }
            continue
        }
        if ($SimulateInterruptedCleanup -and $cleanedDirCount -ge 1) {
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupPending' -Notes 'Simulated interrupted cleanup.')
            Stop-Sc4WithError -Code 'SIMULATED_CLEANUP_INTERRUPTION' -Message "Simulated interrupted cleanup before $dk ($target)."
        }
        if (-not (Test-Path -LiteralPath $target)) {
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupVerified' -Notes 'Already absent.')
            $cleaned.Add("${dk}:${target}") | Out-Null; continue
        }
        if (-not [string]::IsNullOrWhiteSpace($ContainmentRoot)) { [void](Assert-Sc4PathContained -RootDir $ContainmentRoot -CandidatePath $target) }
        $it = Get-Item -LiteralPath $target -Force
        if (($it.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes 'Reparse point detected; refusing delete.')
            $unresolved.Add("${dk}:${target}(ReparsePoint)") | Out-Null; continue
        }
        if ($it.PSIsContainer -and -not [string]::IsNullOrWhiteSpace($res.PositiveIdentity)) {
            if ($res.PositiveIdentity -eq '__EMPTY_AFTER_OWNED_CHILDREN__') {
                $rem = @(Get-ChildItem -LiteralPath $target -Force -ErrorAction SilentlyContinue)
                if ($rem.Count -gt 0) {
                    [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes "Directory not empty after owned child cleanup ($($rem.Count) items remain); refusing delete.")
                    $unresolved.Add("${dk}:${target}(NotEmpty)") | Out-Null; continue
                }
            } else {
                $markerPath = Join-Path $target $res.PositiveIdentity
                if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
                    [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes "Positive identity '$($res.PositiveIdentity)' absent; refusing delete.")
                    $unresolved.Add("${dk}:${target}(MissingPositiveIdentity)") | Out-Null; continue
                }
            }
        }
        [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupPending' -Notes 'Verified ownership; removing.')
        Remove-Item -LiteralPath $target -Recurse -Force
        if (-not (Test-Path -LiteralPath $target)) {
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'CleanupVerified' -Notes 'Removed & absence verified.')
            $cleaned.Add("${dk}:${target}") | Out-Null; $cleanedDirCount++
        } else {
            [void](Update-Sc4OwnershipResource -LedgerPath $LedgerPath -ResourceKey $dk -State 'UnresolvedOwnership' -Notes 'Still present after remove.')
            $unresolved.Add("${dk}:${target}(RemoveFailed)") | Out-Null
        }
    }

    if ($unresolved.Count -gt 0) {
        Stop-Sc4WithError -Code 'CLEANUP_UNRESOLVED_OWNERSHIP' -Message "Cleanup stopped with unresolved/pending resources: $($unresolved -join '; ')"
    }
    return [PSCustomObject]@{ RunId = $RunId; Cleaned = $cleaned.ToArray(); Preserved = $preserved.ToArray(); Unresolved = $unresolved.ToArray(); Complete = $true }
}


function Set-Sc4HardenedDirectoryAcl {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$LiteralPath,
        [Parameter(Mandatory)][ValidateSet('Production','Rehearsal')][string]$Mode,
        [bool]$AllowUsersReadOnly = $true
    )
    $acl = Get-Acl -LiteralPath $LiteralPath
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($r in @($acl.Access)) { [void]$acl.RemoveAccessRule($r) }
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'
    $prop = [Security.AccessControl.PropagationFlags]::None
    $allow = [Security.AccessControl.AccessControlType]::Allow
    if ($Mode -eq 'Production') {
        $sys = New-Object Security.Principal.SecurityIdentifier($script:SidLocalSystem)
        $adm = New-Object Security.Principal.SecurityIdentifier($script:SidBuiltinAdmins)
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sys, 'FullControl', $inherit, $prop, $allow)))
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($adm, 'FullControl', $inherit, $prop, $allow)))
    } else {
        $cur = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($cur, 'FullControl', $inherit, $prop, $allow)))
    }
    if ($AllowUsersReadOnly) {
        $usr = New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545')
        $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($usr, 'ReadAndExecute', $inherit, $prop, $allow)))
    }
    Set-Acl -LiteralPath $LiteralPath -AclObject $acl
}

Export-ModuleMember -Function @(
    'Set-Sc4HardenedDirectoryAcl',
    'Get-Sc4AuthoritativeConstants','Stop-Sc4WithError','Test-Sc4IsElevatedAdmin','Get-Sc4Sha256Hex','Get-Sc4BytesSha256Hex',
    'Write-Sc4AtomicJson','Resolve-Sc4ManifestRelativePath','Assert-Sc4PathContained','Read-Sc4SealedManifest',
    'Test-Sc4CandidateInventory','Test-Sc4AclRuleGrantsMutation','Test-Sc4ProtectedPathTrust','Copy-Sc4VerifiedGroup',
    'Test-Sc4DeployedGroupMatchesSealed','Write-Sc4QualificationFixtureManifest','Initialize-Sc4OwnershipLedger',
    'Update-Sc4OwnershipResource','Write-Sc4RunContext','Read-Sc4RunContext','Invoke-Sc4ServiceRegister',
    'Get-Sc4ServiceState','Invoke-Sc4OwnershipCleanup'
)
