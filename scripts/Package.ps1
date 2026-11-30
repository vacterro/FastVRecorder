param(
    [string]$Source = 'dist\FastVRecorder',
    [string]$ReleaseDir = 'release',
    [string]$Runtime = 'win-x64',
    [string]$Version,
    [switch]$KeepTemporary,
    # Explicit distinction between rebuilding an unpublished local candidate and replacing a
    # published artifact. Without it, a same-version archive with different bytes is refused.
    [switch]$RebuildCandidate,
    # Test seam: invoked at named transaction points so race/corruption regressions can be
    # deterministic instead of timing-based. Not part of the documented packaging interface.
    [scriptblock]$FaultHook = $null
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'PublishSafety.psm1') -Force

function Invoke-PackageFaultPoint {
    param([string]$Point, [string]$Detail = '')
    if ($null -ne $FaultHook) { & $FaultHook $Point $Detail }
}

function Get-PackageRelativePath {
    param([string]$Base, [string]$Path)
    $baseFull = [IO.Path]::GetFullPath($Base).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
    $pathFull = [IO.Path]::GetFullPath($Path)
    if (-not $pathFull.StartsWith($baseFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Path '$Path' is outside '$Base'."
    }
    return $pathFull.Substring($baseFull.Length)
}

function Get-StreamSha256 {
    param([Parameter(Mandatory = $true)][IO.Stream]$Stream)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Stream))).Replace('-', '') }
    finally { $sha.Dispose() }
}

function Assert-PackageableManifestPath {
    <#
    Policy, applied to every manifest entry: the published payload is application output
    plus its own documentation. Runtime data, transaction journals, recovery artefacts and
    lock files are never packageable, even when an externally modified manifest names them.
    #>
    param([string]$Relative)
    if ($Relative -match '^(\.fvr-update|\.publish-staging|config|Recordings|logs)(\\|/|$)' -or
        $Relative -match '^history\.json$' -or
        $Relative -match '(\.part|\.recovered|\.unrecoverable\.json|\.recovery\.json|\.tmp-|\.lock)$') {
        throw "Manifest entry names runtime or transaction data: $Relative"
    }
}

function New-ZipAlias {
    <#
    Windows bsdtar cannot open non-ASCII source names, so such entries are staged under a
    deterministic ASCII alias with the SAME UTF-8 byte length. The alias is replaced by the
    real UTF-8 name inside the finished archive (same length keeps every offset stable).
    #>
    param(
        [string]$Name,
        [int]$Length,
        [System.Collections.Generic.HashSet[string]]$Used)
    if ($Length -lt 1) { throw "Cannot alias an empty archive name." }
    $alphabet = 'abcdefghijklmnopqrstuvwxyz0123456789'
    for ($salt = 0; $salt -lt 10000; $salt++) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            $seed = [Text.Encoding]::UTF8.GetBytes($Name + '|' + $salt)
            $digest = $sha.ComputeHash($seed)
        }
        finally { $sha.Dispose() }
        $builder = New-Object System.Text.StringBuilder
        for ($i = 0; $i -lt $Length; $i++) {
            $null = $builder.Append($alphabet[$digest[$i % $digest.Length] % $alphabet.Length])
        }
        $alias = $builder.ToString()
        if (-not $Used.Contains($alias)) { return $alias }
    }

    throw "Could not allocate a unique archive alias for '$Name'."
}

function Repair-ZipEntryNames {
    <#
    Rewrites central-directory and local-header entry names in place. The aliases were chosen
    with the exact UTF-8 byte length of the final name, so no offset or size field changes; the
    ZIP UTF-8 name flag is set on both headers. This is a deterministic byte transformation and
    therefore independent of the PowerShell host's Deflate implementation.
    #>
    param([string]$ZipPath, [hashtable]$Aliases)
    if ($Aliases.Count -eq 0) { return }
    $bytes = [IO.File]::ReadAllBytes($ZipPath)
    $eocd = -1
    $start = [Math]::Max(0, $bytes.Length - 65557)
    for ($i = $bytes.Length - 22; $i -ge $start; $i--) {
        if ($bytes[$i] -eq 0x50 -and $bytes[$i + 1] -eq 0x4B -and $bytes[$i + 2] -eq 0x05 -and $bytes[$i + 3] -eq 0x06) {
            $eocd = $i
            break
        }
    }
    if ($eocd -lt 0) { throw "Cannot locate the ZIP end-of-central-directory record: $ZipPath" }

    $entries = [BitConverter]::ToUInt16($bytes, $eocd + 10)
    if ($entries -eq 0xFFFF) { throw "ZIP64 archives are not supported for non-ASCII entry names." }
    $centralOffset = [BitConverter]::ToUInt32($bytes, $eocd + 16)
    $position = [int]$centralOffset
    for ($index = 0; $index -lt $entries; $index++) {
        if ([BitConverter]::ToUInt32($bytes, $position) -ne 0x02014B50) {
            throw "Malformed ZIP central directory at offset $position."
        }
        $nameLength = [BitConverter]::ToUInt16($bytes, $position + 28)
        $extraLength = [BitConverter]::ToUInt16($bytes, $position + 30)
        $commentLength = [BitConverter]::ToUInt16($bytes, $position + 32)
        $localOffset = [BitConverter]::ToUInt32($bytes, $position + 42)
        $nameBytes = New-Object byte[] $nameLength
        [Array]::Copy($bytes, $position + 46, $nameBytes, 0, $nameLength)
        $name = [Text.Encoding]::ASCII.GetString($nameBytes)
        if ($Aliases.ContainsKey($name)) {
            $finalBytes = [Text.Encoding]::UTF8.GetBytes([string]$Aliases[$name])
            if ($finalBytes.Length -ne $nameLength) {
                throw "Archive alias length mismatch for '$name'."
            }
            [Array]::Copy($finalBytes, 0, $bytes, $position + 46, $nameLength)
            $centralFlags = [BitConverter]::ToUInt16($bytes, $position + 8) -bor 0x800
            [Array]::Copy([BitConverter]::GetBytes([uint16]$centralFlags), 0, $bytes, $position + 8, 2)

            if ([BitConverter]::ToUInt32($bytes, [int]$localOffset) -ne 0x04034B50) {
                throw "Malformed ZIP local header for '$name'."
            }
            $localNameLength = [BitConverter]::ToUInt16($bytes, [int]$localOffset + 26)
            if ($localNameLength -ne $nameLength) {
                throw "ZIP local/central name length disagree for '$name'."
            }
            [Array]::Copy($finalBytes, 0, $bytes, [int]$localOffset + 30, $nameLength)
            $localFlags = [BitConverter]::ToUInt16($bytes, [int]$localOffset + 6) -bor 0x800
            [Array]::Copy([BitConverter]::GetBytes([uint16]$localFlags), 0, $bytes, [int]$localOffset + 6, 2)
        }

        $position += 46 + $nameLength + $extraLength + $commentLength
    }

    [IO.File]::WriteAllBytes($ZipPath, $bytes)
}

Push-Location $root
$temporary = $null
try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = (Get-Content -LiteralPath (Join-Path $root 'VERSION') -Raw).Trim()
    }
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "VERSION '$Version' is not a plain semantic version."
    }

    $propsPath = Join-Path $root 'Directory.Build.props'
    [xml]$props = Get-Content -LiteralPath $propsPath -Raw
    $propsVersion = [string]$props.Project.PropertyGroup.Version
    if ($propsVersion -ne $Version) {
        throw "VERSION ($Version) and Directory.Build.props ($propsVersion) disagree."
    }

    $sourcePath = if ([IO.Path]::IsPathRooted($Source)) {
        [IO.Path]::GetFullPath($Source)
    }
    else {
        [IO.Path]::GetFullPath((Join-Path $root $Source))
    }
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Container)) {
        throw "Published source folder does not exist: $sourcePath. Run scripts\Publish.ps1 first."
    }
    if (Test-ReparsePoint $sourcePath) {
        throw "Published source folder is a reparse point: $sourcePath"
    }

    $releaseRoot = if ([IO.Path]::IsPathRooted($ReleaseDir)) {
        [IO.Path]::GetFullPath($ReleaseDir)
    }
    else {
        [IO.Path]::GetFullPath((Join-Path $root $ReleaseDir))
    }
    New-Item -ItemType Directory -Path $releaseRoot -Force | Out-Null

    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('fvr-package-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $temporary -Force | Out-Null

    $name = "FastVRecorder-$Version-$Runtime.zip"
    $destination = Join-Path $releaseRoot $name
    $sumsPath = Join-Path $releaseRoot 'SHA256SUMS.txt'
    $exeLabel = "FastVRecorder.exe (inside $Version archive)"

    # Serialize with a concurrent Publish: both use the target's publication lock. The release
    # directory has its own lock so two packaging runs cannot interleave their archive/ledger.
    $result = Invoke-WithPublishLock -LockPath (Join-Path $sourcePath '.fvr-update\publish.lock') -Action {
        $manifestPath = Join-Path $sourcePath 'publish-manifest.json'
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
            throw "publish-manifest.json is missing from $sourcePath; refusing to package unverified output."
        }
        if (Test-ReparsePoint $manifestPath) {
            throw "publish-manifest.json is a reparse point; refusing to trust it."
        }

        # ONE immutable generation: read the bytes first, parse those bytes, and stage exactly
        # those bytes. Nothing later in the transaction re-reads the manifest path for content.
        $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
        $manifestText = [Text.Encoding]::UTF8.GetString($manifestBytes)
        if ($manifestText.Length -gt 0 -and $manifestText[0] -eq [char]0xFEFF) {
            $manifestText = $manifestText.Substring(1)
        }
        $manifest = Read-PublishManifest -Target $sourcePath -Text $manifestText
        if ($null -eq $manifest) {
            throw "publish-manifest.json is missing from $sourcePath; refusing to package unverified output."
        }

        if ($null -eq $temporary) {
            throw "The package scratch directory was not created."
        }
        $snapshotPath = Join-Path $temporary 'publish-manifest.snapshot.json'
        [IO.File]::WriteAllBytes($snapshotPath, $manifestBytes)
        $manifestHash = Get-FileSha256 $snapshotPath

        $files = New-Object System.Collections.Generic.List[string]
        foreach ($property in $manifest.GetEnumerator()) {
            $relative = [string]$property.Key
            $expected = [string]$property.Value
            Assert-PackageableManifestPath $relative
            $full = Resolve-ManifestDestination -Target $sourcePath -Relative $relative
            if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
                throw "Manifest file is missing: $relative"
            }
            if (Test-ReparsePoint $full) {
                throw "Manifest file is a reparse point: $relative"
            }
            $actual = Get-FileSha256 $full
            if (-not $actual.Equals($expected, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Manifest hash mismatch for $relative (expected $expected, got $actual)."
            }
            $files.Add($relative) | Out-Null
        }
        $files.Add('publish-manifest.json') | Out-Null

        $fileSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach ($relative in $files) { $fileSet.Add($relative) | Out-Null }

        # Only manifest-owned files may ship. Runtime data and transaction metadata are excluded
        # by construction; any other unowned file is development output and aborts the package.
        foreach ($file in Get-ChildItem -LiteralPath $sourcePath -File -Recurse -Force) {
            $relative = Get-PackageRelativePath -Base $sourcePath -Path $file.FullName
            if ($fileSet.Contains($relative)) { continue }
            # Asset folders are user-overridable; publish keeps them outside the manifest so a
            # local edit cannot be mistaken for a shipped default.
            if ($relative -match '^(\.fvr-update|\.publish-staging)(\\|/|$)' -or
                $relative -match '^(config|Recordings|logs|themes|languages)(\\|/|$)' -or
                $relative -match '^media\\(?!screenshots\\)' -or
                $relative -match '(\.part|\.recovered|\.unrecoverable\.json|\.tmp-|\.lock)$') {
                continue
            }
            throw "Unowned file would be packaged: $relative"
        }

        # Ordinal ordering, not Sort-Object: the culture-aware comparer differs between Windows
        # PowerShell 5.1 (NLS) and PowerShell 7 (ICU), which reorders entries and changes the ZIP.
        $sorted = [string[]]$files.ToArray()
        [Array]::Sort($sorted, [System.StringComparer]::Ordinal)
        $staging = Join-Path $temporary 'stage'
        New-Item -ItemType Directory -Path $staging -Force | Out-Null

        # Windows bsdtar cannot open source names outside the ANSI code page. Stage those entries
        # under deterministic ASCII aliases of identical UTF-8 length and restore the real names
        # inside the archive afterwards.
        $aliasByFinal = @{}
        $finalByAlias = @{}
        $usedAliases = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
        foreach ($relative in $sorted) {
            if ($relative -match '[^\x00-\x7F]') {
                $alias = New-ZipAlias -Name $relative -Length ([Text.Encoding]::UTF8.GetByteCount($relative)) -Used $usedAliases
                $aliasByFinal[$relative] = $alias
                $finalByAlias[$alias] = $relative
                $usedAliases.Add($alias) | Out-Null
            }
        }

        $fixedTime = [DateTime]::new(2000, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        foreach ($relative in $sorted) {
            $stagedRelative = if ($aliasByFinal.ContainsKey($relative)) { $aliasByFinal[$relative] } else { $relative }
            $destinationFile = Join-Path $staging $stagedRelative
            $directory = Split-Path -Parent $destinationFile
            if ($directory) { New-Item -ItemType Directory -Path $directory -Force | Out-Null }
            $from = if ($relative -eq 'publish-manifest.json') {
                $snapshotPath
            }
            else {
                Resolve-ManifestDestination -Target $sourcePath -Relative $relative
            }
            Copy-Item -LiteralPath $from -Destination $destinationFile -Force
            $item = Get-Item -LiteralPath $destinationFile
            # libarchive stores mtime, atime and ctime in the ZIP extra field; all three must be
            # fixed or two runs of the same content produce different bytes.
            $item.CreationTimeUtc = $fixedTime
            $item.LastWriteTimeUtc = $fixedTime
            $item.LastAccessTimeUtc = $fixedTime
        }

        Invoke-PackageFaultPoint -Point 'after-staging' -Detail $staging
        Invoke-PackageFaultPoint -Point 'after-staging-source' -Detail $sourcePath

        # bsdtar (shipped with Windows) is used instead of .NET's Deflate so the archive bytes do
        # not depend on whether the script runs on PowerShell 5.1 or 7 (different Deflate versions
        # produced different ZIPs for identical content).
        $tar = Join-Path $env:SystemRoot 'System32\tar.exe'
        if (-not (Test-Path -LiteralPath $tar -PathType Leaf)) {
            $tar = (Get-Command tar -ErrorAction Stop).Source
        }
        $listPath = Join-Path $temporary 'files.txt'
        $list = $sorted | ForEach-Object {
            $staged = if ($aliasByFinal.ContainsKey($_)) { $aliasByFinal[$_] } else { $_ }
            $staged.Replace('\', '/')
        }
        # UTF-8 without BOM: ASCII encoding would rewrite non-ASCII entry names to '?'. Aliases
        # are ASCII, so this list is always readable by the Windows tar regardless of code page.
        [IO.File]::WriteAllLines($listPath, [string[]]$list, (New-Object System.Text.UTF8Encoding($false)))
        $zipTemporary = Join-Path $temporary 'package.zip'
        Push-Location $staging
        try {
            & $tar --format=zip -cf $zipTemporary -T $listPath
            if ($LASTEXITCODE -ne 0) { throw "tar failed with exit code $LASTEXITCODE." }
        }
        finally {
            Pop-Location
        }

        Repair-ZipEntryNames -ZipPath $zipTemporary -Aliases $finalByAlias

        # Verify the archive this run produced, entry by entry, against the immutable manifest
        # generation. The source check above proves the inputs; only this pass proves the bytes
        # that will ship.
        Add-Type -AssemblyName System.IO.Compression
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $expected = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::Ordinal)
        foreach ($property in $manifest.GetEnumerator()) {
            $expected[([string]$property.Key).Replace('\', '/')] = [string]$property.Value
        }
        $expected['publish-manifest.json'] = $manifestHash
        $archivedExeHash = $null
        $archive = [IO.Compression.ZipFile]::OpenRead($zipTemporary)
        try {
            if ($archive.Entries.Count -ne $expected.Count) {
                throw "Packaged entry count $($archive.Entries.Count) does not match the manifest count $($expected.Count)."
            }
            $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
            foreach ($entry in $archive.Entries) {
                $entryName = $entry.FullName
                if ([string]::IsNullOrEmpty($entryName) -or $entryName.Contains('\')) {
                    throw "Packaged entry name is invalid: '$entryName'"
                }
                if (-not $expected.ContainsKey($entryName)) {
                    throw "Packaged entry is not manifest-owned: '$entryName'"
                }
                if (-not $seen.Add($entryName)) {
                    throw "Packaged entry appears more than once: '$entryName'"
                }
                $stream = $entry.Open()
                try { $actual = Get-StreamSha256 $stream }
                finally { $stream.Dispose() }
                if (-not $actual.Equals($expected[$entryName], [System.StringComparison]::OrdinalIgnoreCase)) {
                    throw "Packaged bytes do not match the manifest for '$entryName' (expected $($expected[$entryName]), got $actual)."
                }
                if ([string]::Equals($entryName, 'FastVRecorder.exe', [System.StringComparison]::Ordinal)) {
                    # The receipt must describe the verified archive member, never a source file
                    # that may have changed after staging.
                    $archivedExeHash = $actual
                }
            }
            if ($seen.Count -ne $expected.Count) {
                throw "Packaged archive is missing manifest entries ($($seen.Count) of $($expected.Count))."
            }
        }
        finally {
            $archive.Dispose()
        }
        if ($null -eq $archivedExeHash) {
            throw "The package does not contain FastVRecorder.exe; refusing to publish an unusable archive."
        }

        # The candidate must still describe the current source generation: re-verify every input
        # after staging, and require the manifest path to still carry the parsed generation.
        Invoke-PackageFaultPoint -Point 'before-source-reverify' -Detail $sourcePath
        foreach ($property in $manifest.GetEnumerator()) {
            $relative = [string]$property.Key
            $full = Resolve-ManifestDestination -Target $sourcePath -Relative $relative
            $actual = Get-FileSha256 $full
            if (-not $actual.Equals([string]$property.Value, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "Source file changed while the package was being staged: $relative"
            }
        }
        if (-not (Get-FileSha256 $manifestPath).Equals($manifestHash, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "publish-manifest.json changed while the package was being staged; the archive reflects an earlier generation."
        }

        $archiveHash = Get-FileSha256 $zipTemporary
        $archiveSize = (Get-Item -LiteralPath $zipTemporary).Length
        $destinationExisted = Test-Path -LiteralPath $destination -PathType Leaf

        $published = Invoke-WithPublishLock -LockPath (Join-Path $releaseRoot '.package.lock') -Action {
            $keepExisting = $false
            $previousArchive = $null
            if (Test-Path -LiteralPath $destination -PathType Leaf) {
                $existingHash = Get-FileSha256 $destination
                if ($existingHash.Equals($archiveHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                    # Deterministic rebuild of the same generation: keep the existing artefact.
                    $keepExisting = $true
                }
                elseif (-not $RebuildCandidate) {
                    throw "Refusing to replace the published archive '$name' with different bytes (existing $existingHash, candidate $archiveHash). Bump VERSION for a new generation, or use -RebuildCandidate for an unpublished local candidate."
                }
                else {
                    Write-Warning "Rebuilding the unpublished local candidate '$name' (existing $existingHash -> $archiveHash)."
                    $previousArchive = Join-Path $releaseRoot ('.' + $name + '.previous-' + [Guid]::NewGuid().ToString('N'))
                    [IO.File]::Move($destination, $previousArchive)
                }
            }

            $publishedNew = $false
            try {
                if (-not $keepExisting) {
                    $staged = Join-Path $releaseRoot ('.' + $name + '.staging-' + [Guid]::NewGuid().ToString('N'))
                    try {
                        [IO.File]::Copy($zipTemporary, $staged, $false)
                        $stream = [IO.File]::Open($staged, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
                        try { $stream.Flush($true) } finally { $stream.Dispose() }
                        if (-not (Get-FileSha256 $staged).Equals($archiveHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                            throw "The staged release copy does not match the verified archive."
                        }

                        if (Test-Path -LiteralPath $destination -PathType Leaf) {
                            # Another non-cooperating writer created it while we held the lock.
                            $now = Get-FileSha256 $destination
                            if (-not $now.Equals($archiveHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                                throw "Refusing to replace a concurrently published archive with different bytes: $destination"
                            }
                        }
                        else {
                            [IO.File]::Move($staged, $destination)
                            $publishedNew = $true
                        }
                    }
                    finally {
                        if (Test-Path -LiteralPath $staged) { Remove-Item -LiteralPath $staged -Force }
                    }
                }

                # Replace the ledger atomically. Any failure restores the previous local state.
                $lines = if (Test-Path -LiteralPath $sumsPath) { @(Get-Content -LiteralPath $sumsPath) } else { @() }
                $lines = @($lines | Where-Object {
                    $_ -notmatch ([regex]::Escape($name) + '$') -and
                    $_ -notmatch ([regex]::Escape($exeLabel) + '$')
                })
                $newLines = @("$archiveHash  $name", "$archivedExeHash  $exeLabel")
                $lines = $newLines + $lines
                Write-DurableText -Path $sumsPath -Text (($lines -join [Environment]::NewLine) + [Environment]::NewLine)
            }
            catch {
                if ($publishedNew -and (Test-Path -LiteralPath $destination)) {
                    try { Remove-Item -LiteralPath $destination -Force } catch { }
                }
                if ($null -ne $previousArchive -and (Test-Path -LiteralPath $previousArchive)) {
                    try { [IO.File]::Move($previousArchive, $destination) } catch { }
                }
                throw
            }

            if ($null -ne $previousArchive -and (Test-Path -LiteralPath $previousArchive)) {
                Remove-Item -LiteralPath $previousArchive -Force
            }

            [pscustomobject]@{
                entries = $sorted.Count
                bytes = $archiveSize
                sha256 = $archiveHash
                path = $destination
            }
        }

        $published
    }

    Write-Host "Packaged $name" -ForegroundColor Green
    Write-Host "  entries: $($result.entries)"
    Write-Host "  bytes:   $($result.bytes)"
    Write-Host "  sha256:  $($result.sha256)"
    Write-Host "  path:    $($result.path)"
}
finally {
    if ($temporary -and (Test-Path -LiteralPath $temporary)) {
        if ($KeepTemporary) {
            Write-Host "Temporary package kept: $temporary" -ForegroundColor Yellow
        }
        else {
            try { Remove-TreeSafely -Path $temporary } catch { }
        }
    }
    Pop-Location
}
