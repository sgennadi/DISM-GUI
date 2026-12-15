Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-LocalPath([string]$Path) {
    if (-not [IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\',[StringComparison]::Ordinal)) {
        throw 'Release paths must be absolute and local.'
    }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ine 'NTFS') {
        throw 'Release workspace requires fixed NTFS.'
    }
    return $full
}

function Assert-PlainDirectory([string]$Path) {
    $folder = [IO.DirectoryInfo]::new($Path)
    while ($null -ne $folder) {
        if (-not $folder.Exists -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing or reparse-point release directory: $($folder.FullName)"
        }
        $folder = $folder.Parent
    }
}

function New-PrivatePackageDirectory([string]$Path) {
    if ([IO.File]::Exists($Path) -or [IO.Directory]::Exists($Path)) { throw 'Output staging already exists.' }
    Assert-PlainDirectory ([IO.Path]::GetDirectoryName($Path))
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetAccessRuleProtection($true,$false)
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        foreach ($sid in @($identity.User,[Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid,$null),[Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,$null))) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid,[Security.AccessControl.FileSystemRights]::FullControl,([Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [Security.AccessControl.InheritanceFlags]::ObjectInherit),[Security.AccessControl.PropagationFlags]::None,[Security.AccessControl.AccessControlType]::Allow)
            $security.AddAccessRule($rule)
        }
        [IO.FileSystemAclExtensions]::CreateDirectory($security,$Path) | Out-Null
    } finally { $identity.Dispose() }
    Assert-PlainDirectory $Path
}

function Assert-Name([string]$Name) {
    if ($Name -cnotmatch '\A[A-Za-z0-9_-][A-Za-z0-9_. -]{0,99}\z' -or $Name.EndsWith(' ') -or $Name.EndsWith('.') -or $Name.Split('.')[0].TrimEnd(' ') -imatch '\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z') {
        throw "Unsafe release entry name: $Name"
    }
}

function Assert-NativePE([IO.Stream]$Stream,[string]$Architecture,[bool]$Dll,[string]$Name) {
    $machine = @{x86='I386';x64='Amd64';arm64='Arm64'}[$Architecture]
    $magic = if ($Architecture -ceq 'x86') { 'PE32' } else { 'PE32Plus' }
    $Stream.Position = 0
    $reader = [Reflection.PortableExecutable.PEReader]::new($Stream,[Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
    try {
        $headers = $reader.PEHeaders
        $coff = $headers.CoffHeader
        $optional = $headers.PEHeader
        if ($null -eq $optional -or $coff.Machine.ToString() -cne $machine -or $optional.Magic.ToString() -cne $magic -or ($coff.Characteristics -band [Reflection.PortableExecutable.Characteristics]::ExecutableImage) -eq 0 -or [bool]($coff.Characteristics -band [Reflection.PortableExecutable.Characteristics]::Dll) -ne $Dll -or $null -ne $headers.CorHeader -or $coff.NumberOfSections -lt 1 -or (-not $Dll -and $optional.AddressOfEntryPoint -eq 0)) {
            throw "Invalid native PE machine or role: $Name"
        }
    } finally { $reader.Dispose(); $Stream.Position = 0 }
}

function Write-NewFile([string]$Path,[byte[]]$Bytes) {
    $stream = [IO.FileStream]::new($Path,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try { $stream.Write($Bytes,0,$Bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
}

. (Join-Path $PSScriptRoot 'Assert-OfficialWimlib.ps1')

function New-IndependentSignedPackage {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$LicenseDirectory,
        [Parameter(Mandatory)][string]$OutputDirectory,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][ValidateSet('x86','x64','arm64')][string]$Architecture,
        [Parameter(Mandatory)][Security.Cryptography.RSA]$SigningKey,
        [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$WimlibBinaryZip
    )
    if (-not $IsWindows) { throw 'Use Windows PowerShell 7 or later on Windows.' }
    $Architecture = $Architecture.ToLowerInvariant()
    $parsed = [version]::Parse($Version)
    if ($parsed.Build -lt 0 -or $parsed.Revision -ne -1 -or $parsed.ToString(3) -cne $Version) { throw 'Expected canonical stable major.minor.patch release version.' }
    if ($SigningKey.KeySize -lt 3072 -or $SigningKey.KeySize -gt 8192) { throw 'Signing RSA key must be 3072 to 8192 bits.' }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.Reflection.Metadata
    $source = Assert-LocalPath $SourceDirectory
    $licenses = Assert-LocalPath $LicenseDirectory
    $target = Assert-LocalPath $OutputDirectory
    Assert-PlainDirectory $source
    Assert-PlainDirectory $licenses
    $native = Join-Path $source "native/$Architecture"
    Assert-PlainDirectory $native
    Assert-PlainDirectory ([IO.Path]::GetDirectoryName($target))
    if ([IO.Directory]::Exists($target) -or [IO.File]::Exists($target)) { throw 'Release output already exists; no overwrite.' }

    # Explicit package layout. No external CLI, PDB, other RID, or arbitrary
    # source-tree file is implicitly included. Notices must be reviewed by
    # the release owner; their presence is not a licensing determination.
    $files = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    $main = Join-Path $source 'DISM GUI Independent.exe'
    $files.Add('DISM GUI Independent.exe',$main)
    foreach ($entry in [IO.DirectoryInfo]::new($native).EnumerateFileSystemInfos()) {
        if ($entry -isnot [IO.FileInfo] -or $entry.Extension -ine '.dll') { throw "Unexpected native package entry: $($entry.Name)" }
        Assert-Name $entry.Name
        $files.Add("native/$Architecture/$($entry.Name)",$entry.FullName)
    }
    if (-not $files.ContainsKey("native/$Architecture/libwim-15.dll")) { throw 'Architecture-matched libwim-15.dll is missing.' }
    $noticeCount = 0
    foreach ($entry in [IO.DirectoryInfo]::new($licenses).EnumerateFileSystemInfos()) {
        $isPinnedSource = $entry.Name -ceq 'wimlib-1.14.5.tar.gz'
        if ($entry -isnot [IO.FileInfo] -or (-not $isPinnedSource -and ($entry.Extension -inotmatch '\A(?:\.txt|\.md|\.json|\.spdx)?\z'))) { throw "Unexpected license notice entry: $($entry.Name)" }
        Assert-Name $entry.Name
        if ($entry.Length -lt 1 -or $entry.Length -gt 10485760) { throw 'License notice size outside limit.' }
        $files.Add("licenses/$($entry.Name)",$entry.FullName)
        $noticeCount++
    }
    if ($noticeCount -lt 1 -or $files.Count -gt 4096) { throw 'Reviewed license notices required; release entry limit applies.' }

    $staging = Join-Path ([IO.Path]::GetDirectoryName($target)) ('signed-package-' + [guid]::NewGuid().ToString('N'))
    $guards = [Collections.Generic.Dictionary[string,IO.FileStream]]::new([StringComparer]::Ordinal)
    try {
        $total = [long]0
        foreach ($name in ($files.Keys | Sort-Object -CaseSensitive)) {
            $path = $files[$name]
            Assert-PlainDirectory ([IO.Path]::GetDirectoryName($path))
            if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point in release input: $name" }
            $guard = [IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
            $guards.Add($name,$guard)
            if ($guard.Length -lt 1 -or $guard.Length -gt 1073741824 -or $guard.Length -gt 2147483648 - $total) { throw 'Release expanded size outside limit.' }
            $total += $guard.Length
            if ($name.EndsWith('.exe',[StringComparison]::OrdinalIgnoreCase)) {
                Assert-NativePE $guard $Architecture $false $name
                $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($path)
                if ($fileVersion.FileMajorPart -ne $parsed.Major -or $fileVersion.FileMinorPart -ne $parsed.Minor -or $fileVersion.FileBuildPart -ne $parsed.Build -or $fileVersion.FilePrivatePart -ne 0) {
                    throw 'Published executable file version does not match release version.'
                }
            } elseif ($name.EndsWith('.dll',[StringComparison]::OrdinalIgnoreCase)) {
                Assert-NativePE $guard $Architecture $true $name
            }
        }

        Assert-OfficialWimlib $WimlibBinaryZip $Architecture $guards
        New-PrivatePackageDirectory $staging
        $asset = "DISM-GUI-Independent-$Version-win-$Architecture.zip"
        $archivePath = Join-Path $staging $asset
        $archiveStream = [IO.FileStream]::new($archivePath,[IO.FileMode]::CreateNew,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
        try {
            $zip = [IO.Compression.ZipArchive]::new($archiveStream,[IO.Compression.ZipArchiveMode]::Create,$true)
            try {
                foreach ($name in ($guards.Keys | Sort-Object -CaseSensitive)) {
                    $entry = $zip.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal)
                    $inputStream = $guards[$name]
                    $inputStream.Position = 0
                    $outputStream = $entry.Open()
                    try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
                }
            } finally { $zip.Dispose() }
            $archiveStream.Flush($true)
            if ($archiveStream.Length -lt 1 -or $archiveStream.Length -gt 1073741824) { throw 'Release ZIP size outside limit.' }
            $archiveStream.Position = 0
            $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($archiveStream))
            $manifest = [ordered]@{schema=1;product='DISM-GUI-Independent';channel='stable';architecture=$Architecture;version=$Version;asset=$asset;bytes=$archiveStream.Length;sha256=$digest}
            # Verify the generated ZIP entry names and bytes against the
            # still-locked original files before signing the manifest.
            $archiveStream.Position = 0
            $check = [IO.Compression.ZipArchive]::new($archiveStream,[IO.Compression.ZipArchiveMode]::Read,$true)
            try {
                if ($check.Entries.Count -ne $guards.Count) { throw 'Release ZIP file set mismatch.' }
                $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
                foreach ($entry in $check.Entries) {
                    if (-not $seen.Add($entry.FullName) -or -not $guards.ContainsKey($entry.FullName)) { throw 'Unexpected release ZIP member.' }
                    $inputStream = $guards[$entry.FullName]
                    if ($entry.Length -ne $inputStream.Length) { throw 'Release ZIP member length mismatch.' }
                    $inputStream.Position = 0
                    $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($inputStream))
                    $memberStream = $entry.Open()
                    try { $actualHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($memberStream)) } finally { $memberStream.Dispose() }
                    if ($actualHash -cne $expectedHash) { throw 'Release ZIP member hash mismatch.' }
                }
            } finally { $check.Dispose() }
        } finally { $archiveStream.Dispose() }

        $signed = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Compress))
        $signature = $SigningKey.SignData($signed,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)
        if (-not $SigningKey.VerifyData($signed,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)) { throw 'Generated publisher signature did not verify.' }
        Write-NewFile (Join-Path $staging 'release.json') $signed
        Write-NewFile (Join-Path $staging 'release.sig') $signature
        if ((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash -cne $digest) { throw 'Package changed before publication.' }
        # Directory.Move refuses an existing target; unfinished staging is
        # left private for review rather than published or blindly deleted.
        [IO.Directory]::Move($staging,$target)
        [pscustomobject]@{Directory=$target;Version=$Version;Architecture=$Architecture;Asset=$asset;SHA256=$digest;PublisherKeySHA256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($SigningKey.ExportSubjectPublicKeyInfo()))}
    } finally {
        foreach ($guard in $guards.Values) { $guard.Dispose() }
    }
}
Export-ModuleMember -Function New-IndependentSignedPackage
